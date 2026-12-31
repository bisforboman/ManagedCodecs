#!/usr/bin/env python3
"""Writes an MPEG-2 video elementary stream (ITU-T H.262) of random macroblocks that uses what FFmpeg's encoder never
writes: field pictures, field-based, 16x8 and dual prime prediction, concealment vectors, 4:4:4, every macroblock type,
several slices a row, skipped macroblocks and address escapes, matrices of the picture's own. The picture is noise; what
matters is that every syntax element the document allows turns up, and that FFmpeg's decoder says what it decodes to.

The stream keeps to the document: vectors stay inside the reference, and dequantised coefficients inside the 12 bits that
the document saturates to (FFmpeg doesn't, so a stream past them has no reference; Mpeg2DecoderTests has that case).

    mpeg2-random.py out.m2v --seed 1 --size 96x64 --chroma 420 --structure mixed [--progressive] [--pictures 12]

The code tables are read from src/ManagedCodecs.Mpeg2/Mpeg2Codes.cs: a wrong one there would be written and read the same
way, and it is FFmpeg's reading of the stream that shows it.
"""
import argparse
import os
import random
import re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
QUANT, FORWARD, BACKWARD, PATTERN, INTRA = 1, 2, 4, 8, 16
FRAME, TOP, BOTTOM = 3, 1, 2
NON_LINEAR = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 18, 20, 22, 24, 28, 32, 36, 40, 44, 48, 52, 56, 64, 72, 80, 88, 96, 104, 112]
DEFAULT_INTRA = [
    8, 16, 19, 22, 26, 27, 29, 34, 16, 16, 22, 24, 27, 29, 34, 37, 19, 22, 26, 27, 29, 34, 34, 38, 22, 22, 26, 27, 29, 34, 37, 40,
    22, 26, 27, 29, 32, 35, 40, 48, 26, 27, 29, 32, 35, 40, 48, 58, 26, 27, 29, 34, 38, 46, 56, 69, 27, 29, 35, 38, 46, 56, 69, 83]


def read_codes():
    text = open(os.path.join(ROOT, "src/ManagedCodecs.Mpeg2/Mpeg2Codes.cs"), encoding="utf-8").read()
    tables = {}
    for name, body in re.findall(r"const string (\w+)\s*=\s*(.*?);", text, re.S):
        codes = "".join(re.findall(r'"([^"]*)"', body)).split()
        tables[name] = {value: code for code, value in (entry.split(":") for entry in codes)}
    return tables


CODES = read_codes()


def zigzag():
    order = sorted(range(64), key=lambda i: (i // 8 + i % 8, i // 8 if (i // 8 + i % 8) % 2 else i % 8))
    return order


# Figure 7-3, as the document prints it: the place in the scan by row and column.
ALTERNATE = [
    0, 4, 6, 20, 22, 36, 38, 52, 1, 5, 7, 21, 23, 37, 39, 53, 2, 8, 19, 24, 34, 40, 50, 54, 3, 9, 18, 25, 35, 41, 51, 55,
    10, 17, 26, 30, 42, 46, 56, 60, 11, 16, 27, 31, 43, 47, 57, 61, 12, 15, 28, 32, 44, 48, 58, 62, 13, 14, 29, 33, 45, 49, 59, 63]
SCANS = [zigzag(), [ALTERNATE.index(i) for i in range(64)]]


class Bits:
    def __init__(self):
        self.bits = []

    def put(self, value, count):
        if count:
            self.bits.append(format(value & ((1 << count) - 1), f"0{count}b"))

    def code(self, text):
        self.bits.append(text)

    def bytes(self):
        text = "".join(self.bits)
        text += "0" * (-len(text) % 8)
        return int("1" + text, 2).to_bytes(len(text) // 8 + 1, "big")[1:]


def unit(code, bits):
    return b"\0\0\1" + bytes([code]) + bits.bytes()


class Stream:
    def __init__(self, options):
        self.o = options
        self.r = random.Random(options.seed)
        self.width, self.height = map(int, options.size.split("x"))
        self.columns = (self.width + 15) // 16
        self.rows = (self.height + 15) // 16 if options.progressive else 2 * ((self.height + 31) // 32)
        self.chroma = {"420": 1, "422": 2, "444": 3}[options.chroma]
        self.blocks = {1: 6, 2: 8, 3: 12}[self.chroma]
        self.used = {}

    def note(self, what):
        self.used[what] = self.used.get(what, 0) + 1

    def matrix(self, bits, target):
        """One matrix, or none; its values in the block's order go to each of the targets."""
        there = self.r.random() < 0.5
        bits.put(there, 1)
        if there:
            values = [self.r.randint(8, 60) for _ in range(64)]
            for at in SCANS[0]:
                bits.put(values[at], 8)
            for name in target:
                self.matrices[name] = values

    def sequence(self):
        r = self.r
        b = Bits()
        b.put(self.width, 12)
        b.put(self.height, 12)
        b.put(self.o.aspect, 4)
        b.put(3, 4)
        b.put(0x3FFFF, 18)
        b.put(1, 1)
        b.put(112, 10)
        b.put(0, 1)
        self.matrices = {"intra": DEFAULT_INTRA, "inter": [16] * 64, "chroma intra": DEFAULT_INTRA, "chroma inter": [16] * 64}
        self.matrix(b, ["intra", "chroma intra"])
        self.matrix(b, ["inter", "chroma inter"])
        data = unit(0xB3, b)
        b = Bits()
        b.put(1, 4)
        b.put(0x85 if self.chroma > 1 else 0x44, 8)
        b.put(self.o.progressive, 1)
        b.put(self.chroma, 2)
        b.put(self.width >> 12, 2)
        b.put(self.height >> 12, 2)
        b.put(0, 12)
        b.put(1, 1)
        b.put(0, 8)
        b.put(0, 1)
        b.put(0, 7)
        data += unit(0xB5, b)
        if self.o.display:
            b = Bits()
            b.put(2, 4)
            b.put(1, 3)
            b.put(1, 1)
            for value in (5, 6, 5):
                b.put(value, 8)
            width, height = map(int, self.o.display.split("x"))
            b.put(width, 14)
            b.put(1, 1)
            b.put(height, 14)
            data += unit(0xB5, b)
        return data

    def group(self, closed):
        b = Bits()
        b.put(1 << 12, 25)  # time_code: its marker bit
        b.put(closed, 1)
        b.put(0, 1)
        return unit(0xB8, b)

    def picture(self, kind, structure, reference, second, no_other_reference):
        """A picture: kind I, P or B; reference is its temporal_reference; second a frame's second field."""
        r = self.r
        self.kind, self.structure, self.second, self.only_opposite = kind, structure, second, no_other_reference
        frame = structure == FRAME
        b = Bits()
        b.put(reference, 10)
        b.put("IPB".index(kind) + 1, 3)
        b.put(0xFFFF, 16)
        if kind != "I":
            b.put(7, 4)
        if kind == "B":
            b.put(7, 4)
        b.put(0, 1)
        data = unit(0x00, b)
        self.progressive = self.o.progressive or (frame and r.random() < 0.2)
        self.frame_only = self.progressive or (frame and r.random() < 0.2)
        self.concealment = r.random() < 0.4
        self.f_code = [r.randint(2, 5), r.randint(1, 4), r.randint(2, 5), r.randint(1, 4)]
        for i in range(4):
            if not (kind == "B" or (i < 2 and (kind == "P" or self.concealment))):
                self.f_code[i] = 15
        self.precision = r.randint(0, 3)
        self.non_linear, self.intra_format, self.alternate = r.randint(0, 1), r.randint(0, 1), r.randint(0, 1)
        self.top_first = r.randint(0, 1) if frame and not self.o.progressive else 0
        b = Bits()
        b.put(8, 4)
        for code in self.f_code:
            b.put(code, 4)
        b.put(self.precision, 2)
        b.put(structure, 2)
        for flag in (self.top_first, self.frame_only, self.concealment, self.non_linear, self.intra_format, self.alternate, 0,
                     self.progressive and self.chroma == 1, self.progressive, 0):
            b.put(flag, 1)
        data += unit(0xB5, b)
        if r.random() < 0.5:
            b = Bits()
            b.put(3, 4)
            self.matrix(b, ["intra", "chroma intra"])
            self.matrix(b, ["inter", "chroma inter"])
            for name in ("chroma intra", "chroma inter"):
                if self.chroma > 1:
                    self.matrix(b, [name])
                else:
                    b.put(0, 1)
            data += unit(0xB5, b)
            self.note("quant matrix extension")
        if r.random() < 0.3:
            data += b"\0\0\1\xb2" + bytes(r.randint(2, 255) for _ in range(9))
        self.note(f"{kind} {['', 'top field', 'bottom field', 'frame'][structure]}")
        for row in range(self.rows if frame else self.rows // 2):
            column = 0
            while column < self.columns:
                count = self.columns - column
                if count > 1 and r.random() < 0.3:
                    count = r.randint(1, count)
                data += self.slice(row, column, count)
                column += count
        return data

    def set_scale(self, code):
        self.scale = NON_LINEAR[code] if self.non_linear else 2 * code

    def slice(self, row, first, count):
        r = self.r
        b = Bits()
        position = row
        if self.height > 2800:
            b.put(row >> 7, 3)
            position = row & 127
            self.note("slice_vertical_position_extension")
        code = r.randint(1, 31)
        b.put(code, 5)
        self.set_scale(code)
        if r.random() < 0.2:
            b.put(1, 1)
            b.put(self.kind == "I", 1)
            b.put(0, 7)
            for _ in range(r.randint(0, 2)):
                b.put(1, 1)
                b.put(r.randint(0, 255), 8)
        b.put(0, 1)
        self.reset_dc()
        self.pmv = [0] * 8
        self.previous = 0
        skipped = 0
        for i in range(count):
            column = first + i
            if 0 < i < count - 1 and r.random() < self.o.skip and self.can_skip(row, column):
                self.skip()
                skipped += 1
                continue
            increment = column + 1 if i == 0 else skipped + 1
            skipped = 0
            while increment > 33:
                b.code("00000001000")
                increment -= 33
                self.note("address escape")
            b.code(CODES["AddressIncrement"][str(increment)])
            self.macroblock(b, row, column)
        return unit(position + 1, b)

    def reset_dc(self):
        self.dc = [128 << self.precision] * 3

    # Whether a prediction's samples are all in the reference: of the frame, or of a field.
    def inside(self, field, column, top, height, x, y):
        lines = self.rows * 16 // (2 if field else 1)
        return 0 <= 32 * column + x <= 32 * (self.columns - 1) and 0 <= 2 * top + y <= 2 * (lines - height)

    def can_skip(self, row, column):
        if self.kind == "I":
            return False
        if self.kind == "P":
            return not self.only_opposite
        if not self.previous & (FORWARD | BACKWARD):
            return False
        for s in (0, 1):
            if self.previous & (FORWARD << s) and not self.inside(self.structure != FRAME, column, row * 16, 16, self.pmv[s * 2], self.pmv[s * 2 + 1]):
                return False
        return True

    def skip(self):
        self.note(f"{self.kind} skipped")
        self.reset_dc()
        if self.kind == "P":
            self.pmv = [0] * 8

    def macroblock(self, b, row, column):
        r = self.r
        frame = self.structure == FRAME
        table = CODES["Type" + self.kind]
        types = [int(t) for t in table]
        if self.only_opposite:
            types = [t for t in types if t & (FORWARD | INTRA)]
        kind = r.choice([t for t in types if not t & INTRA] or types) if r.random() < 0.8 else r.choice(types)
        motion, vectors = 2 if frame else 1, None
        if kind & (FORWARD | BACKWARD):
            motion, vectors = self.choose_motion(kind, row, column)
        b.code(table[str(kind)])
        self.note(f"{self.kind} type {kind}")
        if kind & (FORWARD | BACKWARD):
            if not (frame and self.frame_only):
                b.put(motion, 2)
            self.note(("frame picture " if frame else "field picture ") + ["", "field", "frame" if frame else "16x8", "dual prime"][motion])
        self.field_dct = 0
        if frame and not self.frame_only and kind & (INTRA | PATTERN):
            self.field_dct = r.randint(0, 1)
            b.put(self.field_dct, 1)
        if kind & QUANT:
            code = r.randint(1, 31)
            b.put(code, 5)
            self.set_scale(code)
        if kind & INTRA:
            if self.concealment:
                x, y = self.random_vector(0, not frame, column, row * 16, 16)
                self.vectors(b, 0, motion, [(r.randint(0, 1), x, y)], None)
                b.put(1, 1)
                self.note("concealment vector")
            else:
                self.pmv = [0] * 8
        else:
            self.reset_dc()
            if vectors is None:
                self.pmv = [0] * 8
            else:
                for s in (0, 1):
                    if kind & (FORWARD << s):
                        self.vectors(b, s, motion, vectors[s], self.dual)
        self.previous = kind
        if kind & INTRA:
            for i in range(self.blocks):
                self.intra_block(b, i)
        elif kind & PATTERN:
            pattern = r.randint(1, 63)
            more = r.randint(0, (1 << (self.blocks - 6)) - 1)
            if self.blocks > 6 and more and r.random() < 0.2:
                pattern = 0
            b.code(CODES["CodedBlockPattern"][str(pattern)])
            b.put(more, self.blocks - 6)
            pattern = pattern << (self.blocks - 6) | more
            for i in range(self.blocks):
                if pattern >> (self.blocks - 1 - i) & 1:
                    self.inter_block(b, i)

    def random_vector(self, s, field, column, top, height):
        """A vector inside both f_code's range and the reference."""
        r = self.r
        lines = self.rows * 16 // (2 if field else 1)
        reach = [16 << (self.f_code[s * 2 + t] - 1) for t in (0, 1)]
        if field and self.structure == FRAME:
            # The predictor is twice the vector, and has the same range (7.6.3.1's note on a frame's field vectors).
            reach[1] //= 2
        if r.random() < 0.3:
            reach = [min(8, v) for v in reach]
        x = r.randint(max(-reach[0], -32 * column), min(reach[0] - 1, 32 * (self.columns - 1 - column)))
        y = r.randint(max(-reach[1], -2 * top), min(reach[1] - 1, 2 * (lines - height - top)))
        return x, y

    def choose_motion(self, kind, row, column):
        r = self.r
        frame = self.structure == FRAME
        motion = 2 if frame else 1
        if not (frame and self.frame_only):
            motion = r.choice([1, 2, 3] if self.kind == "P" and not self.only_opposite else [1, 2])
        self.dual = None
        if motion == 3:
            top, height = (row * 8, 8) if frame else (row * 16, 16)
            for _ in range(20):
                x, y = self.random_vector(0, True, column, top, height)
                self.dual = (r.randint(-1, 1), r.randint(-1, 1))
                if self.dual_inside(column, top, height, x, y):
                    return 3, {0: [(0, x, y)]}
            motion, self.dual = 1, None
        vectors = {}
        for s in (0, 1):
            if not kind & (FORWARD << s):
                continue
            halves = 2 if (motion == 1 if frame else motion == 2) else 1
            vectors[s] = []
            for half in range(halves):
                select = r.randint(0, 1)
                if self.only_opposite:
                    select = 2 - self.structure  # the other parity: the field just decoded
                if frame:
                    top, height = (row * 16, 16) if motion == 2 else (row * 8, 8)
                else:
                    top, height = (row * 16, 16) if motion == 1 else (row * 16 + half * 8, 8)
                x, y = self.random_vector(s, not (frame and motion == 2), column, top, height)
                vectors[s].append((select, x, y))
        return motion, vectors

    def dual_inside(self, column, top, height, x, y):
        for field in (0, 1):
            if self.structure != FRAME and field != self.structure - 1:
                continue
            distance = 1 if self.structure != FRAME or self.top_first == (field == 0) else 3
            half = lambda v: (abs(v * distance) + 1) // 2 * (1 if v >= 0 else -1)
            if not self.inside(True, column, top, height, half(x) + self.dual[0], half(y) + (1 if field else -1) + self.dual[1]):
                return False
        return self.inside(True, column, top, height, x, y)

    def vectors(self, b, s, motion, vectors, dual):
        frame = self.structure == FRAME
        two = motion == 1 if frame else motion == 2
        for i, (select, x, y) in enumerate(vectors):
            if two or (not frame and motion != 3):
                b.put(select, 1)
            for t, value in enumerate((x, y)):
                at = i * 4 + s * 2 + t
                halved = frame and motion != 2 and t == 1
                predictor = self.pmv[at] >> 1 if halved else self.pmv[at]
                self.component(b, self.f_code[s * 2 + t], value - predictor)
                self.pmv[at] = value * 2 if halved else value
                if dual:
                    b.code({0: "0", 1: "10", -1: "11"}[dual[t]])
        if len(vectors) == 1:
            self.pmv[4 + s * 2:6 + s * 2] = self.pmv[s * 2:2 + s * 2]

    def component(self, b, f_code, delta):
        f = 1 << (f_code - 1)
        if delta < -16 * f:
            delta += 32 * f
            self.note("vector wrapped")
        elif delta > 16 * f - 1:
            delta -= 32 * f
            self.note("vector wrapped")
        if delta == 0:
            b.code("1")
            return
        magnitude, residual = divmod(abs(delta) - 1, f)
        b.code(CODES["MotionMagnitude"][str(magnitude + 1)])
        b.put(delta < 0, 1)
        b.put(residual, f_code - 1)

    def intra_block(self, b, i):
        r = self.r
        component = 0 if i < 4 else 1 + (i & 1)
        top = (256 << self.precision) - 1
        dc = r.randint(0, top) if r.random() < 0.2 else min(top, max(0, self.dc[component] + r.randint(-9, 9)))
        delta = dc - self.dc[component]
        self.dc[component] = dc
        self.dc_value = dc << (3 - self.precision)
        size = abs(delta).bit_length()
        b.code(CODES["DcSizeLuma" if component == 0 else "DcSizeChroma"][str(size)])
        b.put(delta if delta > 0 else delta + (1 << size) - 1, size)
        table = "CoefficientsOne" if self.intra_format else "CoefficientsZero"
        self.coefficients(b, table, self.matrices["intra" if component == 0 else "chroma intra"], 1, True)

    def inter_block(self, b, i):
        self.coefficients(b, "CoefficientsZero", self.matrices["inter" if i < 4 else "chroma inter"], 0, False)

    def coefficients(self, b, table, matrix, n, intra):
        r = self.r
        scan = SCANS[self.alternate]
        style = r.random()
        count = r.choice([0, 1, 2, 3, 5]) if style < 0.7 else r.randint(5, 30) if style < 0.9 else 2
        first = not intra
        # What a picture's own transform could give, about: a block of only large coefficients would overflow the 16 bits
        # between FFmpeg's two passes, where its scalar and vector code part.
        room = 2800 - (self.dc_value if intra else 0)
        for _ in range(max(count, first)):
            run = r.choice([0, 0, 1, 2, 3, r.randint(0, 40)])
            if n + run > 63:
                if first or r.random() < 0.5:
                    run = 63 - n
                else:
                    break
            n += run
            weight = matrix[scan[n]] * self.scale
            # The largest level that stays inside 12 bits: 2 * level + 1 is what a non-intra one multiplies.
            most = min(2047, (min(2047, room) * 32 // weight - (not intra)) // 2)
            if most < 1:
                if not first:
                    break
                most = 1
            # Small ones where there are many, so that the transform's sums stay in a picture's range.
            level = r.randint(1, min(most, 40)) if style >= 0.9 and r.random() < 0.7 else r.randint(1, min(most, r.choice([1, 2, 3, 6])))
            if style >= 0.98:
                level = most
            room -= (2 * level + (not intra)) * weight // 32
            negative = r.random() < 0.5
            code = CODES[table].get(f"{run},{level}")
            if first and run == 0 and level == 1:
                b.code("1")
                b.put(negative, 1)
            elif code and r.random() < 0.97:
                b.code(code)
                b.put(negative, 1)
            else:
                b.code("000001")
                b.put(run, 6)
                b.put(-level if negative else level, 12)
                self.note("escape")
            first = False
            n += 1
            if n > 63:
                break
        b.code("0110" if table == "CoefficientsOne" else "10")

    def frame(self, kind, reference, first):
        r = self.r
        fields = {"frame": False, "field": True, "mixed": r.random() < 0.5}[self.o.structure]
        if not fields:
            return self.picture(kind, FRAME, reference, False, False)
        order = r.choice([(TOP, BOTTOM), (BOTTOM, TOP)])
        other = r.choice("IP") if kind == "I" else kind
        return self.picture(kind, order[0], reference, False, False) + self.picture(other, order[1], reference, True, first and other == "P")

    def write(self):
        r = self.r
        data = self.sequence() + self.group(True)
        # In coded order: I or P, then the B pictures shown before it.
        left, shown, first = self.o.pictures, 0, True
        while left > 0:
            between = 0 if first or self.o.no_b else min(r.randint(0, 2), left - 1)
            if not first and r.random() < 0.15:
                data += self.sequence()
            data += self.frame("I" if first or r.random() < 0.15 else "P", shown + between, first)
            for i in range(between):
                data += self.frame("B", shown + i, False)
            shown += between + 1
            left -= between + 1
            first = False
        return data + b"\0\0\1\xb7"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("output")
    parser.add_argument("--seed", type=int, required=True)
    parser.add_argument("--size", default="96x64")
    parser.add_argument("--chroma", choices=["420", "422", "444"], default="420")
    parser.add_argument("--structure", choices=["frame", "field", "mixed"], default="mixed")
    parser.add_argument("--progressive", action="store_true", help="progressive_sequence: frames only")
    parser.add_argument("--pictures", type=int, default=12, help="frames, each of one picture or two fields")
    parser.add_argument("--skip", type=float, default=0.2, help="how often a macroblock that may be skipped is")
    parser.add_argument("--no-b", action="store_true", help="no B pictures")
    parser.add_argument("--aspect", type=int, default=1, help="aspect_ratio_information")
    parser.add_argument("--display", help="a sequence display extension with this size, and colours")
    parser.add_argument("--list", action="store_true", help="say how often each thing was written")
    options = parser.parse_args()
    if options.progressive:
        options.structure = "frame"
    stream = Stream(options)
    with open(options.output, "wb") as file:
        file.write(stream.write())
    if options.list:
        for what, count in sorted(stream.used.items()):
            print(f"{count:6} {what}")


if __name__ == "__main__":
    main()
