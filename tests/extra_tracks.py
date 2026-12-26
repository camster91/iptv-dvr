"""Adds what real channels carry besides picture and sound to a clip made by ffmpeg: ad markers (common in the US) or teletext subtitles (common in the UK)."""
import struct

PID = 0x1f0


def crc(data):
    value = 0xffffffff
    for byte in data:
        value ^= byte << 24
        for _ in range(8):
            value = ((value << 1) ^ 0x04c11db7) & 0xffffffff if value & 0x80000000 else (value << 1) & 0xffffffff
    return struct.pack('>I', value)


def add(clip, kind):
    markers = kind == 'markers'
    entry = (b'\x86' if markers else b'\x06') + struct.pack('>H', 0xe000 | PID) + (b'\xf0\x00' if markers else b'\xf0\x07\x56\x05eng\x09\x00')
    tag = b'\x05\x04CUEI' if markers else b''
    out, counter = bytearray(), 0
    for number, at in enumerate(range(0, len(clip), 188), 1):
        packet = clip[at:at + 188]
        if ((packet[1] & 31) << 8) | packet[2] == 0x1000 and packet[1] & 0x40:  # the list of tracks
            section = packet[5:]
            body = section[:3 + (((section[1] & 15) << 8) | section[2]) - 4]
            info = ((body[10] & 15) << 8) | body[11]
            body = body[:10] + struct.pack('>H', 0xf000 | (info + len(tag))) + body[12:12 + info] + tag + body[12 + info:] + entry
            body = body[:1] + struct.pack('>H', 0xb000 | (len(body) + 1)) + body[3:]
            packet = (packet[:5] + body + crc(body)).ljust(188, b'\xff')
        out += packet
        if number % 200:
            continue
        head = b'\x47' + struct.pack('>H', 0x4000 | PID) + bytes([0x10 | counter])
        if markers:
            section = b'\xfc\x30\x11' + bytes(7) + b'\xff\xf0' + bytes(4)
            extra = head + b'\x00' + section + crc(section)
        else:
            text = b'\x10' + (b'\x02\x2c\xf4\xe4' + b'\x15' * 42) * 3
            pts = 126000 + number * 900
            stamp = bytes([0x21 | ((pts >> 29) & 14), (pts >> 22) & 255, 1 | ((pts >> 14) & 254), (pts >> 7) & 255, 1 | ((pts << 1) & 254)])
            extra = head + b'\x00\x00\x01\xbd' + struct.pack('>H', len(text) + 8) + b'\x84\x80\x05' + stamp + text
        out += extra[:188].ljust(188, b'\xff')
        counter = (counter + 1) & 15
    return bytes(out)
