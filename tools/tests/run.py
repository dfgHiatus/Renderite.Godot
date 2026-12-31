"""Tests the texture formats and the parser of unity's shader files, without the game. Needs Python, the .NET SDK and Godot.

  python tools/tests/run.py

Godot's path comes from the environment variable GODOT, or from gdvm. The checks are in Tests.cs. This makes the files they read, because
.NET can't write LZMA and Resonite's shader files can't be in the repository.
"""
import lzma, os, random, struct, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
PATH = b"C:/made/up/" + b"ab" * 150 + b"/abc_0000001f/Unlit.shader"  # Tests.cs has the same


def godot_path():
    if "GODOT" in os.environ:
        return os.environ["GODOT"]
    return subprocess.run(["gdvm", "show", "csharp:4.8.0-stable"], capture_output=True, text=True, check=True).stdout.strip()


def pack_lzma(data, lc=3, lp=0, pb=2, dictionary=1 << 19):
    filters = [{"id": lzma.FILTER_LZMA1, "dict_size": dictionary, "lc": lc, "lp": lp, "pb": pb}]
    return struct.pack("<BI", (pb * 5 + lp) * 9 + lc, dictionary) + lzma.compress(data, lzma.FORMAT_RAW, filters=filters)


def pack_lz4(data):
    """Repeats become matches that overlap themselves, that's enough to need everything in the format"""
    def more(length):
        return b"" if length < 15 else b"\xff" * ((length - 15) // 255) + bytes([(length - 15) % 255])

    result, literals, position = b"", b"", 0
    while position < len(data):
        distance, length = 0, 0
        for d in range(1, min(position, 4) + 1):
            n = 0
            while position + n < len(data) - 5 and data[position + n] == data[position + n - d]:
                n += 1
            if n > length:
                distance, length = d, n
        if length < 4:
            literals += data[position:position + 1]
            position += 1
            continue
        result += bytes([min(len(literals), 15) << 4 | min(length - 4, 15)]) + more(len(literals)) + literals + struct.pack("<H", distance) + more(length - 4)
        literals, position = b"", position + length
    return result + bytes([min(len(literals), 15) << 4]) + more(len(literals)) + literals


PACK = {0: lambda data: data, 1: pack_lzma, 2: pack_lz4, 3: pack_lz4}


def bundle(blocks, info_flags=0, version=6):
    """blocks: (compression, data)"""
    packed = [PACK[kind](data) for kind, data in blocks]
    info = bytes(16) + struct.pack(">I", len(blocks))
    for (kind, data), result in zip(blocks, packed):
        info += struct.pack(">IIH", len(data), len(result), kind)
    packed_info = PACK[info_flags & 63](info)
    start = b"UnityFS\0" + struct.pack(">I", version) + b"5.x.x\0" + b"2019.4.19f1\0"
    start += struct.pack(">QIII", 0, len(packed_info), len(info), info_flags)
    if version >= 7:
        start += bytes(-len(start) % 16)
    content = b"".join(packed)
    return start + (content + packed_info if info_flags & 0x80 else packed_info + content)


def write_files(folder):
    def write(name, data):
        with open(os.path.join(folder, name), "wb") as f:
            f.write(data)

    noise = random.Random(1)
    before = bytes(range(256)) + bytes(5000) + b"other text, no.shade\0"
    after = b"\0" + noise.randbytes(100)
    data = before + PATH + after
    late = bytes(40000) + data  # LZMA is unpacked in steps
    half = len(before) + 50
    write("plain.bundle", bundle([(0, data)]))
    write("lz4.bundle", bundle([(2, data)], 2))
    write("lz4hc.bundle", bundle([(3, data)], 3 | 0x80, 7))
    write("lzma.bundle", bundle([(1, late)], 1))
    write("aligned.bundle", bundle([(1, data)], 2, 7))
    write("blocks.bundle", bundle([(2, data[:half]), (1, data[half:])], 2))
    write("mixed.bundle", bundle([(0, before), (1, bytes(1000)), (3, PATH[:20]), (0, PATH[20:] + after)]))

    words = [noise.randbytes(noise.randint(1, 12)) for _ in range(300)]
    text = b"".join(noise.choice(words) for _ in range(20000))
    far = noise.randbytes(3000)
    # literals, all kinds of matches, distances of all lengths
    text = far + text + bytes(3000) + b"".join(struct.pack("<If", i, i / 7) for i in range(3000)) + noise.randbytes(200000) + far
    for lc, lp, pb in (3, 0, 2), (0, 0, 0), (4, 0, 4), (1, 3, 1), (0, 4, 3):
        write(f"{lc}{lp}{pb}.lzma", pack_lzma(text, lc, lp, pb))
    write("unpacked", text)


def main():
    build = subprocess.run(["dotnet", "build", os.path.join(HERE, "Tests.csproj"), "-v", "q", "-clp:ErrorsOnly"], capture_output=True, text=True)
    if build.returncode:
        sys.exit(build.stdout)
    with tempfile.TemporaryDirectory() as folder:
        write_files(folder)
        try:
            # Godot's window version on Windows only writes to a pipe
            godot = subprocess.run([godot_path(), "--headless", "--path", HERE, "--script", "res://Tests.cs", "--", folder],
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
        except subprocess.TimeoutExpired:
            sys.exit("FAILED: it hangs")
    print(godot.stdout.decode(errors="replace"))
    # without the last line it didn't get to the end
    sys.exit(0 if godot.returncode == 0 and b"checks passed" in godot.stdout else f"FAILED, exit code {godot.returncode}")


if __name__ == "__main__":
    main()
