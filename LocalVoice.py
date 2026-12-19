"""Private pipe worker. One model per process, no audio device or network."""
import os
import re
import struct
import sys
from pathlib import Path

import numpy as np


# Speaker, pitch ratio, synthesis speed, low-frequency boost, gain, pause in ms.
# Playback speed remains independent. These settings use local weights.
PROFILES = {
    "piper": ("lessac", 1., 1., 0., 1., 0),
    "willow": ("lessac", 1.045, .90, .06, .80, 290),
    "hazel": ("hfc_female", .92, 1., .24, 1.40, 180),
    "ivy": ("amy", 1.02, 1.08, .30, .85, 125),
}


# Local menu labels for selected LibriTTS-R speaker indices.
SPEAKERS = dict(amber=0, brook=1, dawn=4, jade=9, rose=10, pearl=17,
                blake=3, dean=5, finn=6, glen=8, kent=16, wade=19)
PROFILES.update({name: ("libritts_r", 1., .96, 0., 1., 120) for name in SPEAKERS})


def load(profile="piper"):
    import sherpa_onnx as so
    speaker = PROFILES[profile][0]
    stem = f"en_US-{speaker}-medium"
    d = Path("vits-piper-" + stem)
    model = dict(vits=so.OfflineTtsVitsModelConfig(
        model=str(d / (stem + ".onnx")), tokens=str(d / "tokens.txt"),
        data_dir=str(d / "espeak-ng-data")))
    config = so.OfflineTtsModelConfig(num_threads=2, provider="cpu", **model)
    return so.OfflineTts(so.OfflineTtsConfig(model=config))


def render(engine, text, profile="piper"):
    audio = engine.generate(text, sid=SPEAKERS.get(profile, 0), speed=PROFILES[profile][2])
    return finish(np.asarray(audio.samples, dtype=np.float32), audio.sample_rate, text, profile)


def finish(samples, rate, text, profile):
    _, pitch, _, warmth, gain, pause = PROFILES[profile]
    if not samples.size or not np.isfinite(samples).all():
        raise ValueError("Missing audio")
    if rate * pitch != 24000:
        positions = np.arange(0, samples.size, rate * pitch / 24000)
        samples = np.interp(positions, np.arange(samples.size), samples)
    if warmth and samples.size >= 49:
        kernel = np.hanning(49)
        bass = np.convolve(samples, kernel / kernel.sum(), mode="same")
        samples = gain * (samples + warmth * bass)
        samples /= max(1., np.max(np.abs(samples)) / .97)
    # Keep a short breath at sentence boundaries, never at a mid-sentence split.
    if not text.rstrip().rstrip('"\'\u201d\u2019)]').endswith((".", "?", "!")):
        pause = 0
    return (np.clip(samples, -1, 1) * 32767).astype("<i2").tobytes() + bytes(pause * 48)


def _runtime_directory():
    """Prefer a newer registered Microsoft C++ runtime for this worker only."""
    if sys.platform != "win32" or sys.maxsize <= 2**32:
        return None
    import ctypes as c
    kernel = c.WinDLL("kernel32")
    version = c.WinDLL("version")

    def file_version(folder):
        path = str(Path(folder) / "msvcp140.dll")
        size = version.GetFileVersionInfoSizeW(path, None)
        if not size:
            return (0, 0)
        buf = c.create_string_buffer(size)
        info = c.POINTER(c.c_uint32)()
        length = c.c_uint32()
        if (version.GetFileVersionInfoW(path, 0, size, buf)
                and version.VerQueryValueW(buf, "\\", c.byref(info), c.byref(length))
                and length.value >= 16):
            return info[2], info[3]
        return (0, 0)

    family = "Microsoft.VCLibs.140.00.UWPDesktop_8wekyb3d8bbwe"
    count, size = c.c_uint32(), c.c_uint32()
    args = c.byref(count), c.byref(size)
    if kernel.GetPackagesByPackageFamily(family, args[0], None, args[1], None) != 122:
        return None
    names = (c.c_wchar_p * count.value)()
    data = c.create_unicode_buffer(size.value)
    if kernel.GetPackagesByPackageFamily(family, args[0], names, args[1], data):
        return None
    path = c.create_unicode_buffer(32768)
    if not 0 < kernel.GetSystemDirectoryW(path, len(path)) < len(path):
        return None
    best, folder = file_version(path.value), None
    for name in names:
        if name and "_x64__" in name:
            size.value = len(path)
            if not kernel.GetPackagePathByFullName(name, c.byref(size), path):
                candidate = file_version(path.value)
                if candidate > best:
                    best, folder = candidate, path.value
    return folder


_runtime_handle = None


def load_timed(profile="hazel"):
    global _runtime_handle
    if _runtime_handle is None:
        try:
            folder = _runtime_directory()
            if folder:
                _runtime_handle = os.add_dll_directory(folder)
        except (AttributeError, OSError):
            pass  # Older Windows or no registered package. Use normal DLL search.
    import json
    import onnx
    import onnxruntime as ort
    from piper_tts import PiperConfig, PiperVoice
    from piper_tts.patch_voice_with_alignment import add_alignment_output

    stem = f"en_US-{PROFILES[profile][0]}-medium"
    folder = Path("vits-piper-" + stem)
    with (folder / (stem + ".onnx.json")).open(encoding="utf8") as stream:
        config = PiperConfig.from_dict(json.load(stream))
    # Expose the existing phoneme widths in memory. Keep the voice file intact.
    model = onnx.load(folder / (stem + ".onnx"))
    add_alignment_output(model)
    options = ort.SessionOptions()
    options.intra_op_num_threads = 2
    options.inter_op_num_threads = 1
    options.add_session_config_entry("session.intra_op.allow_spinning", "0")
    options.add_session_config_entry("session.inter_op.allow_spinning", "0")
    session = ort.InferenceSession(model.SerializeToString(), sess_options=options,
                                   providers=["CPUExecutionProvider"])
    return PiperVoice(config=config, session=session, espeak_data_dir=folder / "espeak-ng-data")


_WORD = re.compile(r"[^\W_]+(?:['\u2019][^\W_]+)*")
_PROSODY = frozenset("^$\u02c8\u02cc\u02d0\u02d1\u02b2_")
_BOUNDARY = frozenset(" ,.!?;:$^\u2014")


def lexical_groups(text):
    tokens = list(_WORD.finditer(text))
    groups = []
    for i, token in enumerate(tokens):
        if (i and token[0].isdecimal() and tokens[i-1][0].isdecimal() and
                text[tokens[i-1].end():token.start()] in (".", ",")):
            groups[-1] = (groups[-1][0], i)
        else:
            groups.append((i, i))
    return tokens, groups


def phones(symbols):
    sequence, offsets, breaks = [], [], set()
    for i, symbol in enumerate(symbols):
        if symbol in _BOUNDARY or symbol.isspace():
            breaks.add(len(sequence))
        elif symbol not in _PROSODY:
            sequence.append("t" if symbol == "\u027e" else symbol)
            offsets.append(i)
    return "".join(sequence), offsets, breaks


def find_cut(full, breaks, prefix, suffix):
    left, right = len(prefix), len(full) - len(suffix)
    if not prefix or not suffix:
        return None
    matches_left, matches_right = full.startswith(prefix), full.endswith(suffix)
    if left == right and (matches_left or matches_right or left in breaks):
        return left
    if matches_left and (not matches_right or left in breaks):
        return left
    if matches_right:
        return right
    if abs(left - right) > 3:
        return None
    bounds = range(max(1, min(left, right)-1), min(len(full), max(left, right)+2))
    candidates = [i for i in bounds if i in breaks]
    return candidates[0] if len(candidates) == 1 else None


def align_words(engine, text, symbols, samples, ratio):
    tokens, groups = lexical_groups(text)
    full, offsets, breaks = phones(symbols)
    if not full or not groups or len(text) > 700 or len(tokens) > 100:
        return []
    cuts = [0]
    # eSpeak joins words such as "in the" and expands figures. Compare both
    # sides of a text boundary with the sounds in the actual synthesis.
    def sequence(value):
        return phones(symbol for row in engine.phonemize(value) for symbol in row)[0]

    for start, _ in groups[1:]:
        pos = tokens[start].start()
        if pos > 0 and text[pos-1] in "$\u00a3\u20ac" and tokens[start][0].isdecimal():
            pos -= 1
        cut = find_cut(full, breaks, sequence(text[:pos]), sequence(text[pos:]))
        if cut is None or cut <= cuts[-1] or cut >= len(full):
            return []
        cuts.append(cut)
    cuts.append(len(full))

    result = []
    for (first, last), start, stop in zip(groups, cuts, cuts[1:]):
        left, right = offsets[start], offsets[stop-1] + 1
        while left > 0 and symbols[left-1] in ("\u02cc", "\u02c8"):
            left -= 1
        while right < len(symbols) and symbols[right] in ("\u02d0", "\u02d1", "\u02b2"):
            right += 1
        a, b = round(samples[left] * ratio), round(samples[right] * ratio)
        if b <= a or (result and a < result[-1][-1]):
            return []
        result.append((first, last + 1, a, b))
    return result


def spoken_input(text):
    # In a chat, doubled brackets are ordinary text. Never interpret bracketed
    # passages as a request to supply raw pronunciation data to Piper.
    return re.sub(r"\[{2,}|\]{2,}", lambda match: match[0][0], text)


def timed_audio(engine, text, profile="hazel"):
    from piper_tts import SynthesisConfig

    _, pitch, speed, *_ = PROFILES[profile]
    text = spoken_input(text)
    parts, symbols, samples = [], [], [0]
    # All agent voices share a session. Select the requested speaker on every
    # clip, including the first one after a switch between conversations.
    config = SynthesisConfig(speaker_id=SPEAKERS.get(profile), normalize_audio=False,
                             length_scale=1.0 / speed)
    for chunk in engine.synthesize(text, config, include_alignments=True):
        parts.append(chunk.audio_float_array)
        for item in chunk.phoneme_alignments or ():
            symbols.append(item.phoneme)
            samples.append(samples[-1] + int(item.num_samples))
    raw = np.concatenate(parts)
    rate = engine.config.sample_rate
    pcm = finish(raw, rate, text, profile)
    marks = []
    if samples[-1] == len(raw):
        try:
            marks = align_words(engine, text, symbols, samples, 24000 / (rate * pitch))
        except (RuntimeError, ValueError, IndexError):
            marks = []
    return pcm, marks


def serve():
    # Keep native library messages off the binary output channel.
    with os.fdopen(os.dup(1), "wb") as out:
        os.dup2(2, 1)
        profile = sys.argv[-1]
        multi = profile in SPEAKERS
        timed = (profile == "hazel" or multi) and "--timed" in sys.argv
        engine = load_timed(profile) if timed else load(profile)
        stream = sys.stdin.buffer
        while header := stream.read(4):
            length, = struct.unpack("<I", header)
            if not 0 < length <= 65536:
                raise ValueError("Invalid input size")
            data = stream.read(length)
            if len(data) != length:
                return
            text = data.decode("utf-8")
            if multi:
                profile, _, text = text.partition("\n")
                if profile not in SPEAKERS or not text:
                    raise ValueError("Invalid speaker request")
            if timed:
                pcm, marks = timed_audio(engine, text, profile)
            else:
                pcm = render(engine, text, profile)
            out.write(struct.pack("<I", len(pcm)))
            out.write(pcm)
            if timed:
                out.write(struct.pack("<I", len(marks)))
                for mark in marks:
                    out.write(struct.pack("<IIII", *mark))
            out.flush()


if __name__ == "__main__":
    serve()
