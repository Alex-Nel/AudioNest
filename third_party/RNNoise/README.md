# RNNoise native libraries

AudioNest calls the native C API directly. `Directory.Build.targets` copies
one library into each app or test host, using the target runtime identifier
or the local SDK architecture for ordinary builds. **Building and running
AudioNest does not require Python, Zig, or a system installation of RNNoise.**
Distribute the whole publish directory, including `licenses/RNNoise-LICENSE.txt`.

| Targets | File | Compiler target |
| --- | --- | --- |
| `win-x64`, `win-arm64` | `rnnoise.dll` | Windows GNU, system UCRT |
| `linux-x64`, `linux-arm64` | `librnnoise.so` | Linux GNU, glibc 2.28 baseline |
| `osx-x64`, `osx-arm64` | `librnnoise.dylib` | macOS 12+, libSystem |

All six targets use [Yellow-Dog-Man/rnnoise at f0b73e38](https://github.com/Yellow-Dog-Man/rnnoise/tree/f0b73e38c029660bc6e010b583b406f6470f8a1b)
and its built-in `src/rnn_data.c` model. The exact archive digest, compiler
targets and flags are in `build.py`. The upstream notice is in [LICENSE.txt](LICENSE.txt).
`SHA256SUMS` records the distributed bytes before release signing.

## Verify

From the repository root, `python third_party/RNNoise/build.py` checks
the six file headers, CPU architectures and SHA-256 hashes offline using
only the Python standard library. The main CI workflow runs this check
and verifies the library copied into each tested desktop publish.

## Reproduce or update

Use a clean Python 3.12 virtual environment on Windows x64, the reference
cross-compilation host. The requirements file pins that host's Zig 0.14.1
wheel by hash. No macOS or Linux SDK downloads are needed.

```powershell
python -m pip install --only-binary=:all: --require-hashes -r third_party/RNNoise/requirements-win-x64.txt
python third_party/RNNoise/build.py --check-rebuild
```

This downloads and verifies the pinned source archive, builds all six targets
in a temporary directory and compares every byte without modifying the checkout.
The RNNoise reproducibility workflow runs on changes to this directory,
monthly, and on manual dispatch.

For an intentional update, review the new upstream code, license, model,
480-sample frame size and one-frame processing delay. Update the revision and
archive hash in `build.py`, then run `python third_party/RNNoise/build.py --update`.
Only this mode replaces the checked-in libraries and `SHA256SUMS`. Re-run both
verification steps, review the changes together and run the native CI matrix.
Cross-compiling a library does not test audio processing on its target CPU.
