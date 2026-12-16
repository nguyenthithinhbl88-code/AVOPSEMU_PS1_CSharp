#!/usr/bin/env python3
"""Tạo test.bin: đĩa tự viết (ISO9660, mode 2) để thử đường BIOS -> CD -> EXE.
Chương trình trên đĩa chỉ tô màn hình xanh lá. Dùng: python3 make_test_disc.py [test.bin]"""
import struct, sys

def both16(v): return struct.pack('<H', v) + struct.pack('>H', v)
def both32(v): return struct.pack('<I', v) + struct.pack('>I', v)
def bcd(v): return v // 10 * 16 + v % 10

def record(name, lba, size, is_dir=False):
    n = 33 + len(name); n += n & 1
    r = bytes([n, 0]) + both32(lba) + both32(size) + bytes(7) + bytes([2 if is_dir else 0, 0, 0]) + both16(1) + bytes([len(name)]) + name
    return r.ljust(n, b'\0')

# MIPS: ghi GP1/GP0 rồi lặp mãi
def lui(rt, v): return 0x3C000000 | rt << 16 | v
def ori(rt, rs, v): return 0x34000000 | rs << 21 | rt << 16 | v
def sw(rt, off, base): return 0xAC000000 | base << 21 | rt << 16 | off
def li(rt, v): return [lui(rt, v >> 16), ori(rt, rt, v & 0xFFFF)]

code = [lui(8, 0x1F80)]
for port, value in [(0x1814, 0x05000000), (0x1810, 0x0200FF00), (0x1810, 0), (0x1810, 0x01E00280), (0x1814, 0x03000000)]:
    code += li(9, value) + [sw(9, port, 8)]
base = 0x80010000
code += [0x08000000 | ((base + len(code) * 4) >> 2 & 0x3FFFFFF), 0]
body = struct.pack(f'<{len(code)}I', *code).ljust(2048, b'\0')
header = bytearray(2048); header[:8] = b'PS-X EXE'
struct.pack_into('<4I', header, 0x10, base, 0, base, len(body))
struct.pack_into('<I', header, 0x30, 0x801FFF00)
exe = bytes(header) + body
cnf = b'BOOT = cdrom:\\TEST.EXE;1\r\nTCB = 4\r\nEVENT = 10\r\nSTACK = 801FFF00\r\n'

total = 300
root = record(b'\0', 20, 2048, True) + record(b'\1', 20, 2048, True) + record(b'SYSTEM.CNF;1', 21, len(cnf)) + record(b'TEST.EXE;1', 22, len(exe))
pvd = bytearray(2048); pvd[:7] = b'\x01CD001\x01'
pvd[8:40] = b'PLAYSTATION'.ljust(32); pvd[40:72] = b'AVOPSTEST'.ljust(32)
pvd[80:88] = both32(total); pvd[120:124] = both16(1); pvd[124:128] = both16(1); pvd[128:132] = both16(2048)
pvd[132:140] = both32(10); struct.pack_into('<I', pvd, 140, 18); struct.pack_into('>I', pvd, 148, 19)
pvd[156:190] = record(b'\0', 20, 2048, True)
sectors = {16: pvd, 17: b'\xffCD001\x01',
           18: struct.pack('<BBIH', 1, 0, 20, 1) + b'\0\0', 19: struct.pack('>BBIH', 1, 0, 20, 1) + b'\0\0',
           20: root, 21: cnf, 22: exe[:2048], 23: exe[2048:]}

with open(sys.argv[1] if len(sys.argv) > 1 else 'test.bin', 'wb') as f:
    for lba in range(total):
        a = lba + 150
        head = b'\0' + b'\xff' * 10 + b'\0' + bytes([bcd(a // 4500), bcd(a // 75 % 60), bcd(a % 75), 2])
        f.write((head + bytes([0, 0, 8, 0]) * 2 + bytes(sectors.get(lba, b'')).ljust(2048, b'\0')).ljust(2352, b'\0'))
