"""Deterministic tests for the phoneme-to-script mapper, without a voice install."""
import runpy
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

with patch.dict(sys.modules, numpy=object()):
    worker = runpy.run_path(str(Path(__file__).resolve().parents[1] / "LocalVoice.py"))


class Fixture:
    def __init__(self, phones):
        self.phones = phones

    def phonemize(self, text):
        return [list(self.phones[text.strip()])]


def timing(script, phones, sounds, scale=1):
    return worker["align_words"](Fixture(phones), script, sounds,
                                 [i * 100 for i in range(len(sounds) + 1)], scale)


class HazelTiming(unittest.TestCase):
    def test_shared_model_selects_the_requested_speaker_for_each_clip(self):
        timed = worker["timed_audio"]
        engine = Mock()
        engine.config.sample_rate = 24000
        engine.synthesize.return_value = [SimpleNamespace(
            audio_float_array=[0], phoneme_alignments=[SimpleNamespace(phoneme="a", num_samples=1)])]
        finish = Mock(return_value=b"pcm")
        with patch.dict(sys.modules, piper_tts=SimpleNamespace(SynthesisConfig=SimpleNamespace)), \
             patch.dict(timed.__globals__, np=SimpleNamespace(concatenate=lambda parts: parts[0]), finish=finish):
            for profile, speaker in [("kent", 16), ("blake", 3), ("dean", 5), ("kent", 16)]:
                self.assertEqual(timed(engine, "A", profile), (b"pcm", [(0, 1, 0, 1)]))
                config = engine.synthesize.call_args.args[1]
                self.assertEqual(config.speaker_id, speaker)
                self.assertEqual(config.length_scale, 1 / .96)
                finish.assert_called_with([0], 24000, "A", profile)

    def test_joined_words_and_pitch(self):
        self.assertEqual(timing("in the", {"in": "in", "the": "dh"}, "^indh$", 1.2),
                         [(0, 1, 120, 360), (1, 2, 360, 600)])

    def test_stress_length_and_pause(self):
        sounds = "^\u02c8ki\u02d0, \u02c8do\u02d0$"
        self.assertEqual(timing("key, dough", {"key,": "ki", "dough": "do"}, sounds),
                         [(0, 1, 100, 500), (1, 2, 700, 1100)])

    def test_repeated_words(self):
        self.assertEqual(timing("go go go", {"go": "go", "go go": "go go"}, "gogogo"),
                         [(0, 1, 0, 200), (1, 2, 200, 400), (2, 3, 400, 600)])

    def test_figure_is_one_mark_with_all_script_ordinals(self):
        self.assertEqual(timing("pay $1,230.00", {"pay": "pei", "$1,230.00": "abcd"}, "pei abcd"),
                         [(0, 1, 0, 300), (1, 4, 400, 800)])

    def test_unknown_boundary_requests_recognition(self):
        self.assertEqual(timing("one two", {"one": "q", "two": "p"}, "abcdefgh"), [])
        self.assertEqual(timing("one two", {"one": "", "two": "tu"}, "wun tu"), [])
        self.assertEqual(timing("?!", {}, ""), [])

    def test_untrusted_text_cannot_supply_phonemes(self):
        self.assertEqual(worker["spoken_input"]("Read [[[this]]] [[link]]."), "Read [this] [link].")
        self.assertEqual(worker["spoken_input"]("Don't change [this] or 2\u00d7."), "Don't change [this] or 2\u00d7.")


if __name__ == "__main__":
    unittest.main(testRunner=unittest.TextTestRunner(stream=sys.stdout))
