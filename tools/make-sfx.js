// Synthesizes the placeholder dog sounds. Replace the .wav files with real recordings any time.
const fs = require('fs');
const path = require('path');
const RATE = 22050;

function synth(seconds, sample) {
  const n = Math.round(seconds * RATE);
  const out = Buffer.alloc(44 + n * 2);
  out.write('RIFF', 0); out.writeUInt32LE(36 + n * 2, 4); out.write('WAVEfmt ', 8);
  out.writeUInt32LE(16, 16); out.writeUInt16LE(1, 20); out.writeUInt16LE(1, 22);
  out.writeUInt32LE(RATE, 24); out.writeUInt32LE(RATE * 2, 28);
  out.writeUInt16LE(2, 32); out.writeUInt16LE(16, 34);
  out.write('data', 36); out.writeUInt32LE(n * 2, 40);
  let phase = 0;
  for (let i = 0; i < n; i++) {
    const { freq, amp, noise = 0 } = sample(i / RATE);
    phase += (2 * Math.PI * freq) / RATE;
    const tone = Math.sin(phase) + 0.5 * Math.sin(2 * phase) + 0.3 * Math.sin(3 * phase);
    const v = amp * (tone / 1.8 + noise * (Math.random() * 2 - 1));
    out.writeInt16LE(Math.round(Math.max(-1, Math.min(1, v)) * 30000), 44 + i * 2);
  }
  return out;
}

const env = (t, length) => (t < 0 || t > length ? 0 : Math.min(1, t / 0.012) * Math.pow(1 - t / length, 1.4));

const bark = synth(0.36, t => {
  const local = t < 0.18 ? t : t - 0.18;
  return { freq: 520 - 1700 * local, amp: 0.9 * env(local, 0.15), noise: 0.25 };
});
const whimper = synth(0.8, t => {
  const local = t < 0.4 ? t : t - 0.4;
  return { freq: 850 - 600 * local + 25 * Math.sin(2 * Math.PI * 11 * t), amp: 0.4 * env(local, 0.36) };
});

const dir = path.join(__dirname, '..', 'wwwroot', 'sfx');
fs.writeFileSync(path.join(dir, 'bark.wav'), bark);
fs.writeFileSync(path.join(dir, 'whimper.wav'), whimper);
