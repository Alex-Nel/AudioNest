"""Verify the bundled libraries, or rebuild all six with the pinned Zig compiler."""

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile
import urllib.request


ROOT = Path(__file__).resolve().parent
REVISION = "f0b73e38c029660bc6e010b583b406f6470f8a1b"
SOURCE_SHA256 = "c44365dacfb0425916e9f4cfa204a79d4a014b957c68464229fc54dfa4f39e68"
ZIG = [sys.executable, "-m", "ziglang"]
ZIG_VERSION = "0.14.1"
TARGETS = {
    "win-x64/rnnoise.dll": "x86_64-windows-gnu",
    "win-arm64/rnnoise.dll": "aarch64-windows-gnu",
    "linux-x64/librnnoise.so": "x86_64-linux-gnu.2.28",
    "linux-arm64/librnnoise.so": "aarch64-linux-gnu.2.28",
    "osx-x64/librnnoise.dylib": "x86_64-macos.12.0",
    "osx-arm64/librnnoise.dylib": "aarch64-macos.12.0",
}


def check_architecture(data, name):
    """Check binary format, shared-library type and CPU without loading foreign code."""
    arm = "-arm64/" in name
    if name.endswith(".dll"):
        pe = struct.unpack_from("<I", data, 60)[0]
        signature, machine = struct.unpack_from("<4sH", data, pe)
        flags, magic = struct.unpack_from("<HH", data, pe + 22)
        return (data[:2] == b"MZ" and signature == b"PE\0\0" and flags & 0x2000
                and magic == 0x20B and machine == (0xAA64 if arm else 0x8664))
    if name.endswith(".so"):
        return (data[:6] == b"\x7fELF\x02\x01" and
                struct.unpack_from("<HH", data, 16) == (3, 183 if arm else 62))
    magic, cpu, _, kind = struct.unpack_from("<IIII", data)
    return magic == 0xFEEDFACF and cpu == (0x100000C if arm else 0x1000007) and kind == 6


def manifest(directory):
    lines = []
    for name in TARGETS:
        data = (directory / name).read_bytes()
        if len(data) < 64 or not check_architecture(data, name):
            raise ValueError(f"Wrong library format or architecture: {name}")
        lines.append(f"{hashlib.sha256(data).hexdigest()}  {name}\n")
    return "".join(lines)


def build(directory):
    if subprocess.check_output([*ZIG, "version"], text=True).strip() != ZIG_VERSION:
        raise RuntimeError(f"Use ziglang=={ZIG_VERSION} to rebuild RNNoise")

    archive = directory / "rnnoise.tar.gz"
    url = f"https://codeload.github.com/Yellow-Dog-Man/rnnoise/tar.gz/{REVISION}"
    urllib.request.urlretrieve(url, archive)
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise RuntimeError("RNNoise source archive checksum mismatch")
    with tarfile.open(archive) as source:
        source.extractall(directory, filter="data")

    # Match upstream CMake. The bundled model is in rnn_data.c. Avoid host CPU
    # tuning, machine-specific debug paths and differences in input order.
    source_dir = directory / f"rnnoise-{REVISION}"
    files = sorted(p.relative_to(source_dir) for p in (source_dir / "src").glob("*.c"))
    for name, target in TARGETS.items():
        output = directory / name
        output.parent.mkdir()
        flags = ["-shared", "-s"]
        if name.endswith(".dylib"):
            flags = ["-dynamiclib", "-Wl,-install_name,@rpath/librnnoise.dylib"]
        elif name.endswith(".so"):
            flags += ["-fPIC", "-Wl,-soname,librnnoise.so", "-lm", "-lc"]
        subprocess.run([
            *ZIG, "cc", "-target", target, *flags,
            "-O3", "-g0", "-ffp-contract=off", "-fvisibility=hidden",
            "-DCOMPILE_OPUS", "-DRNNOISE_BUILD", "-DDLL_EXPORT", "-Iinclude", "-Isrc",
            *files, "-o", output,
        ], cwd=source_dir, check=True, env={**os.environ, "SOURCE_DATE_EPOCH": "0"})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    options = parser.add_mutually_exclusive_group()
    options.add_argument("--check-rebuild", action="store_true", help="rebuild in isolation and compare bytes")
    options.add_argument("--update", action="store_true", help="replace the libraries and SHA256SUMS after a successful build")
    args = parser.parse_args()
    sums = ROOT / "SHA256SUMS"
    if not args.update:
        if manifest(ROOT) != sums.read_text(encoding="ascii"):
            raise ValueError("RNNoise checksums differ from SHA256SUMS")
        print("All six RNNoise architectures and checksums verified.")
        if not args.check_rebuild:
            return

    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        build(directory)
        hashes = manifest(directory)
        if args.update:
            for name in TARGETS:
                (ROOT / name).parent.mkdir(exist_ok=True)
                shutil.copyfile(directory / name, ROOT / name)
            sums.write_text(hashes, encoding="ascii", newline="\n")
            print(hashes, end="")
        else:
            for name in TARGETS:
                if (directory / name).read_bytes() != (ROOT / name).read_bytes():
                    raise ValueError(f"Rebuild differs: {name}")
            print("All six rebuilt libraries are byte-identical.")


if __name__ == "__main__":
    main()
