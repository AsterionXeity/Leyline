# RNNoise

Leyline's Noise Suppression effect runs [RNNoise](https://github.com/xiph/rnnoise) by Jean-Marc Valin and Xiph.Org,
under the BSD license in `COPYING` (which must ship with the app).

- `win-x64/rnnoise.dll` is built from the RNNoise 0.2 source release
  (`rnnoise-0.2.tar.gz`, sha256 `90fce4b00b9ff24c08dbfe31b82ffd43bae383d85c5535676d28b0a2b11c0d37`),
  including its built-in model, with `build.cmd`, unmodified. The build is reproducible: sha256
  `9fedfc91a38be428c9366252413e86acf2b24d74610a1a256b6b4a107f972f8a`.
- The project copies the DLL and `COPYING` (as `rnnoise-COPYING.txt`) next to `Leyline.exe`.
- RNNoise takes 48 kHz mono frames of 480 samples (10 ms) on the 16-bit scale; `src/Leyline/Audio/Fx/NoiseSuppressionNode.cs` wraps it.
