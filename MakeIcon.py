"""Regenerate the small speech bubble mark. Only asset authors need Pillow."""
from pathlib import Path
from struct import pack
from io import BytesIO

from PIL import Image, ImageDraw


def icon(size):
    scale = 4
    image = Image.new("RGBA", (size * scale, size * scale))
    draw = ImageDraw.Draw(image)

    def point(value):
        return round(value * size * scale / 64)

    def box(*coordinates):
        return tuple(map(point, coordinates))

    ink = "#13202D"
    draw.rounded_rectangle(box(1, 1, 63, 63), radius=point(15),
                           fill=ink, outline="#536477", width=max(scale, point(2)))
    draw.polygon([box(14, 37), box(14, 54), box(29, 43)], fill="#FFB879")
    draw.rounded_rectangle(box(8, 11, 56, 46), radius=point(11), fill="#FFB879")
    for x, top, bottom in ((17, 25, 33), (25, 21, 37), (33, 17, 41), (41, 23, 35)):
        draw.rounded_rectangle(box(x, top, x + 4, bottom), radius=point(2), fill=ink)
    return image.resize((size, size), Image.Resampling.LANCZOS)


def encode_frame(size):
    image = icon(size)
    if size == 256:
        stream = BytesIO()
        image.save(stream, "PNG")
        return stream.getvalue()

    # The desktop app uses .NET Framework's Icon.ToBitmap for the header.
    # Give it a native 32-bit DIB with bottom-up pixels and a transparent mask.
    stride = ((size + 31) // 32) * 4
    mask = bytearray(stride * size)
    alpha = image.getchannel("A").tobytes()
    for y in range(size):
        for x in range(size):
            if alpha[(size - 1 - y) * size + x] == 0:
                mask[y * stride + x // 8] |= 0x80 >> (x % 8)
    header = pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, size * size * 4, 0, 0, 0, 0)
    pixels = image.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes("raw", "BGRA")
    return header + pixels + mask


if __name__ == "__main__":
    sizes = (16, 20, 24, 32, 40, 48, 64, 128, 256)
    frames = [encode_frame(size) for size in sizes]

    output = bytearray(pack("<HHH", 0, 1, len(frames)))
    offset = 6 + 16 * len(frames)
    for size, frame in zip(sizes, frames):
        output.extend(pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(frame), offset))
        offset += len(frame)
    for frame in frames:
        output.extend(frame)
    Path(__file__).with_name("Reader.ico").write_bytes(output)
