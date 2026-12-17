#!/usr/bin/env python3
"""messages-video-still, the program the image ships, against real, broken and hostile videos.

    check.py <messages-video-still>

Run by the image's build as an ordinary user. Needs djpeg (libjpeg-turbo-utils) to look at the pictures."""
import os
import random
import struct
import subprocess
import sys
import time
from pathlib import Path

DECODER = sys.argv[1]
SAMPLES = Path(__file__).parent / 'samples'
READY = b'messages-video-still confined\n'
LONGEST = 960
RED, GREEN, BLUE, WHITE = (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 255)
UPRIGHT = (RED, GREEN, BLUE, WHITE)


def check(holds, what):
    if not holds:
        raise SystemExit('FAIL ' + what)


def still(video, longest=LONGEST):
    """The picture, or None. Whatever the video, the process must confine itself first and end in time, by itself: one
    the kernel ended made a forbidden call, crashed or met a limit, which none of these videos should bring it to."""
    began = time.monotonic()
    done = subprocess.run([DECODER, str(longest)], input=video, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env={}, timeout=20)
    check(done.stdout.startswith(READY), 'it read before it said it was confined')
    check(done.stderr == b'', 'it wrote to the log')
    check(done.returncode in (0, 1), 'exit status ' + str(done.returncode))
    still.longest = max(still.longest, time.monotonic() - began)
    picture = done.stdout[len(READY):]
    return picture if done.returncode == 0 else None


still.longest = 0


def look(picture):
    """Width, height and the color in the middle of each quarter."""
    check(picture.startswith(b'\xff\xd8\xff') and picture.endswith(b'\xff\xd9'), 'the picture is no whole JPEG')
    image = subprocess.run(['djpeg', '-ppm'], input=picture, stdout=subprocess.PIPE, check=True).stdout
    kind, size, most, pixels = image.split(b'\n', 3)
    width, height = map(int, size.split())
    check(kind == b'P6' and most == b'255' and len(pixels) == width * height * 3, 'djpeg gave no plain picture')

    def at(x, y):
        start = (y * width + x) * 3
        return tuple(pixels[start:start + 3])
    return width, height, tuple(at(x, y) for y in (height // 4, height * 3 // 4) for x in (width // 4, width * 3 // 4))


def same(seen, wanted, within):
    return all(abs(a - b) <= within for one, other in zip(seen, wanted) for a, b in zip(one, other))


def shows(name, video, width, height, quarters=UPRIGHT, within=45, longest=LONGEST):
    picture = still(video, longest)
    check(picture is not None, name + ': no picture')
    seen = look(picture)
    check(seen[:2] == (width, height), name + ': ' + str(seen[:2]) + ', not ' + str((width, height)))
    check(same(seen[2], quarters, within), name + ': the quarters are ' + str(seen[2]))


def sample(name):
    return (SAMPLES / name).read_bytes()


def pictures():
    shows('H.264, turned', sample('h264-turned.mp4'), 540, 960)
    shows('HEVC', sample('hevc.mov'), 960, 540)
    # HDR read as ordinary colors is paler than it was drawn.
    shows('HEVC, HDR, turned', sample('hevc-hdr-turned.mov'), 540, 960, within=110)
    shows('H.264, interlaced', sample('interlaced.mp4'), 960, 540)
    # 12:11 pixels, as H.263 has at this size: 192 wide once they are square.
    shows('H.263', sample('h263.3gp'), 192, 144)
    shows('MPEG-4', sample('mpeg4.3gp'), 320, 240)
    shows('a smaller picture asked for', sample('hevc.mov'), 320, 180, longest=320)
    print('PASS H.264, HEVC, HDR HEVC, H.263 and MPEG-4 give an upright JPEG of their size, at most 960 on a side')


def turns():
    """All eight ways a file can say its picture lies, written into the H.264 sample. Each names where the stored
    picture's corners go, so the stored picture (found by asking for no turn) says what each must show."""
    video = bytearray(sample('h264-turned.mp4'))
    track = video.index(b'tkhd')
    # Version 0: 4 of type, 4 of version and flags, 20 of times and ids, 16 of layout, then the matrix.
    matrix = track + 4 + 4 + 20 + 16

    def turned(a, b, c, d):
        one = 0x10000
        struct.pack_into('>9i', video, matrix, a * one, b * one, 0, c * one, d * one, 0, 0, 0, 0x40000000)
        return bytes(video)

    flat = look(still(turned(1, 0, 0, 1)))
    check(flat[:2] == (960, 540), 'the stored picture is ' + str(flat[:2]))
    tl, tr, bl, br = flat[2]
    cases = {
        (1, 0, 0, 1): (tl, tr, bl, br), (-1, 0, 0, 1): (tr, tl, br, bl), (1, 0, 0, -1): (bl, br, tl, tr), (-1, 0, 0, -1): (br, bl, tr, tl),
        (0, 1, -1, 0): (bl, tl, br, tr), (0, -1, 1, 0): (tr, br, tl, bl), (0, 1, 1, 0): (tl, bl, tr, br), (0, -1, -1, 0): (br, tr, bl, tl),
    }
    for turn, wanted in cases.items():
        across = turn[0] != 0
        shows('turn ' + str(turn), turned(*turn), 960 if across else 540, 540 if across else 960, wanted, 12)
    print('PASS Every quarter turn and mirroring a file records is done to the picture')


def held(process):
    lines = Path('/proc/%s/status' % process).read_text().splitlines()
    return {name: value.strip() for name, _, value in (line.partition(':') for line in lines)}


def confined_first():
    """The shipped program itself, stopped before it has been sent a byte: the kernel says what holds it."""
    process = subprocess.Popen([DECODER, str(LONGEST)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env={})
    try:
        check(process.stdout.readline() == READY, 'it never said it was confined')
        time.sleep(0.2)
        # A container has a filter of its own, which this process is under too: the program's is one more.
        status, mine = held(process.pid), held('self')
        check(status['Seccomp'] == '2' and int(status['Seccomp_filters']) == int(mine['Seccomp_filters']) + 1 and status['NoNewPrivs'] == '1',
              'the kernel is not filtering it')
        check(process.poll() is None and status['State'].startswith('S') and status['Threads'] == '1', 'it is not one thread waiting for its input')
        limits = Path('/proc/%d/limits' % process.pid).read_text()
        for name, most in (('Max cpu time', 10), ('Max address space', 512 << 20), ('Max core file size', 0)):
            line = next(line for line in limits.splitlines() if line.startswith(name))
            soft, hard = line[len(name):].split()[:2]
            check(soft == hard == str(most), name + ' is ' + soft + ' and ' + hard)
    finally:
        process.kill()
        process.wait()
    print('PASS The shipped program is filtered and limited by the kernel before it is sent a byte')


def refusals():
    video = sample('h264-turned.mp4')
    check(still(b'') is None and still(b'\0' * 4096) is None and still(b'not a video') is None, 'a picture came from no video')
    check(still(sample('sound.mp4')) is None, 'a picture came from sound alone')
    for part in range(1, 8):
        still(video[:len(video) * part // 8])
    # Its pictures overwritten, its index whole.
    media = video.index(b'mdat') + 4
    check(still(video[:media + 40] + os.urandom(len(video) - media - 1200) + video[-1160:]) is None, 'a picture came from noise')
    # Arguments that aren't one whole number.
    for arguments in ([], ['0'], ['5000'], ['960x'], ['-960'], ['960', 'file:/etc/passwd']):
        done = subprocess.run([DECODER, *arguments], input=video, stdout=subprocess.PIPE, env={}, timeout=20)
        check(done.returncode == 64 and done.stdout == b'', 'it took ' + str(arguments))
    print('PASS Nothing, noise, sound alone, damage and wrong arguments give no picture')


def unfolds():
    """A few kilobytes that unfold into a picture of 200 MB: refused by its size, before the memory is asked for."""
    check(still(sample('huge.mp4')) is None, 'a picture came from one larger than any phone makes')
    print('PASS A small file that unfolds into a huge picture gives none')


def endless():
    """Input that never stops: the memory limit ends the reading."""
    process = subprocess.Popen([DECODER, str(LONGEST)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env={})
    piece, sent = b'\0' * (1 << 20), 0
    began = time.monotonic()
    try:
        while time.monotonic() - began < 20:
            process.stdin.write(piece)
            sent += 1
    except BrokenPipeError:
        pass
    code = process.wait(20)
    check(code == 1 and sent <= 513, 'endless input: exit ' + str(code) + ' after ' + str(sent) + ' MB')
    check(process.stdout.read() == READY, 'endless input gave something')
    print('PASS Input without an end is refused at the memory limit')


def hostile():
    """Damaged copies of every sample, the same ones each run: whatever each does to the decoder, it ends in time."""
    chance = random.Random(231)
    pictures = ended = 0
    rounds = int(os.environ.get('ROUNDS', '60'))
    for path in sorted(SAMPLES.iterdir()):
        for _ in range(rounds):
            video = bytearray(path.read_bytes())
            for _ in range(chance.choice((1, 4, 32))):
                at = chance.randrange(len(video))
                if chance.random() < 0.5:
                    video[at] = chance.choice((0, 0xff, 0x7f, 0x80, chance.randrange(256)))
                else:
                    video[at:at + 4] = struct.pack('>I', chance.choice((0, 1, 0x7fffffff, 0xffffffff, len(video), chance.getrandbits(32))))
            picture = still(bytes(video))
            if picture is not None:
                pictures += 1
                check(picture.startswith(b'\xff\xd8\xff'), 'a damaged ' + path.name + ' gave something that is no JPEG')
            else:
                ended += 1
    print('PASS %d damaged videos each ended in time: %d with a picture, %d with none, the slowest in %.1f s' % (pictures + ended, pictures, ended, still.longest))


confined_first()
pictures()
turns()
refusals()
unfolds()
endless()
hostile()
