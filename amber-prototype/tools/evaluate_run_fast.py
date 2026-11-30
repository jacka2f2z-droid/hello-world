#!/usr/bin/env python3
"""Local candidate scorer; not published or run on Windows.

Preserves the frozen evaluator's diagnostic semantics, while skipping further
pixel reconstruction after non-uniformity is established. Every row's filter
byte, all CRCs, decompression length and stream completion are still checked.
No capture or network access. Original evaluator source remains unchanged.
"""
import struct
import zlib
import evaluate_run as baseline
from evaluate_run import MAX_FILE, MAX_PIXELS

def png_diagnostic(data):
    """CRC/structure + exact non-uniform test for non-interlaced 8-bit PNG.

    Supported pixel formats: grayscale, RGB, grayscale-alpha, RGBA. Palette
    and interlaced PNG remain explicitly unassessed rather than guessed.
    Alpha is composited over white solely for this diagnostic.
    """
    info = {"png_structurally_valid": False, "pixel_decode_supported": False,
            "non_uniform_over_white": None, "width": None, "height": None}
    try:
        if not data.startswith(b"\x89PNG\r\n\x1a\n"):
            raise ValueError("PNG signature missing")
        pos, chunks, idat, ihdr, ended = 8, 0, bytearray(), None, False
        while pos < len(data):
            if pos + 12 > len(data):
                raise ValueError("truncated PNG chunk")
            size = struct.unpack(">I", data[pos:pos + 4])[0]
            kind = data[pos + 4:pos + 8]
            if size > MAX_FILE or pos + 12 + size > len(data):
                raise ValueError("invalid PNG chunk length")
            body = data[pos + 8:pos + 8 + size]
            crc = struct.unpack(">I", data[pos + 8 + size:pos + 12 + size])[0]
            if zlib.crc32(kind + body) & 0xffffffff != crc:
                raise ValueError("PNG CRC mismatch")
            if chunks == 0 and kind != b"IHDR":
                raise ValueError("IHDR must be first")
            if kind == b"IHDR":
                if ihdr is not None or size != 13:
                    raise ValueError("invalid IHDR")
                ihdr = struct.unpack(">IIBBBBB", body)
            elif kind == b"IDAT":
                idat.extend(body)
            elif kind == b"IEND":
                if size != 0:
                    raise ValueError("invalid IEND")
                ended = True
            pos += size + 12
            chunks += 1
            if ended:
                break
        if not ended or pos != len(data) or ihdr is None or not idat:
            raise ValueError("incomplete PNG")
        width, height, depth, color, compression, filtering, interlace = ihdr
        info.update(width=width, height=height)
        if width <= 0 or height <= 0 or width * height > MAX_PIXELS:
            raise ValueError("PNG dimensions out of evaluator limits")
        if compression != 0 or filtering != 0:
            raise ValueError("unsupported PNG compression/filter method")
        channels = {0: 1, 2: 3, 4: 2, 6: 4}.get(color)
        if depth != 8 or channels is None or interlace != 0:
            info.update(png_structurally_valid=True, note="pixel format not decoded; non-uniformity unknown")
            return info
        stride = width * channels
        expected = (stride + 1) * height
        decoder = zlib.decompressobj()
        raw = decoder.decompress(bytes(idat), expected + 1)
        if len(raw) != expected or not decoder.eof or decoder.unused_data or decoder.unconsumed_tail:
            raise ValueError("PNG decoded length/stream mismatch")
        previous = bytearray(stride)
        first_color, non_uniform = None, False
        for y in range(height):
            offset = y * (stride + 1)
            mode = raw[offset]
            row = bytearray(raw[offset + 1:offset + 1 + stride])
            if mode > 4:
                raise ValueError("invalid PNG row filter")
            # Every row filter is still validated. Once two rendered colors
            # exist, later pixels cannot change this boolean diagnostic.
            # CRC, complete bounded decompression and stream length were checked above.
            if non_uniform:
                continue
            for x in range(stride):
                left = row[x - channels] if x >= channels else 0
                above = previous[x]
                upper_left = previous[x - channels] if x >= channels else 0
                if mode == 1:
                    predictor = left
                elif mode == 2:
                    predictor = above
                elif mode == 3:
                    predictor = (left + above) // 2
                elif mode == 4:
                    p = left + above - upper_left
                    distances = (abs(p - left), abs(p - above), abs(p - upper_left))
                    predictor = (left, above, upper_left)[distances.index(min(distances))]
                else:
                    predictor = 0
                row[x] = (row[x] + predictor) & 255
            for x in range(0, stride, channels):
                pixel = row[x:x + channels]
                rgb = tuple(pixel[:3]) if color in (2, 6) else (pixel[0],) * 3
                alpha = pixel[-1] if color in (4, 6) else 255
                rendered = tuple((c * alpha + 255 * (255 - alpha) + 127) // 255 for c in rgb)
                if first_color is None:
                    first_color = rendered
                elif rendered != first_color:
                    non_uniform = True
                    break
            previous = row
        info.update(png_structurally_valid=True, pixel_decode_supported=True, non_uniform_over_white=non_uniform)
    except (ValueError, struct.error, zlib.error) as error:
        info["error"] = str(error)
    return info


if __name__ == "__main__":
    baseline.png_diagnostic = png_diagnostic
    baseline.SCORER_VERSION = "1.0-fast-candidate"
    raise SystemExit(baseline.main())
