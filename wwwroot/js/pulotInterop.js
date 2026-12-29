// Browser APIs only. Every decision lives in C# (Services/VoiceController.cs).
window.pulot = (() => {
  let dotnet;
  const call = (method, ...args) => dotnet?.invokeMethodAsync(method, ...args);

  // ---------- mic + analyser + recorder ----------
  const RATE = 16000;
  let ctx, stream, analyser, recorder, frame, mode, lang, bargeIn;
  let recognition, wantRecognition = false;
  let level = 0, lastReport = 0;

  async function startMic(sttMode, sttLang, voiceBargeIn) {
    stopMic();
    mode = sttMode; lang = sttLang; bargeIn = voiceBargeIn;
    stream = await navigator.mediaDevices.getUserMedia({
      audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true },
    });
    ctx = new AudioContext({ sampleRate: RATE });
    await ctx.resume();
    const source = ctx.createMediaStreamSource(stream);
    analyser = ctx.createAnalyser();
    analyser.fftSize = 512;
    source.connect(analyser);
    meter();
    if (mode === 'gemini') startRecorder(source);
    else startRecognition();
  }

  function stopMic() {
    wantRecognition = false;
    recognition?.abort();
    recognition = null;
    cancelAnimationFrame(frame);
    if (recorder) recorder.onaudioprocess = null;
    recorder = null;
    stream?.getTracks().forEach(t => t.stop());
    ctx?.close();
    stream = ctx = analyser = null;
    setLevel(0);
  }

  // The orb follows the level every frame through a CSS variable; C# only gets ~8 updates a second.
  const setLevel = v => document.documentElement.style.setProperty('--level', v.toFixed(3));

  function meter() {
    const data = new Float32Array(analyser.fftSize);
    const tick = now => {
      analyser.getFloatTimeDomainData(data);
      const rms = Math.sqrt(data.reduce((s, x) => s + x * x, 0) / data.length);
      level = Math.max(Math.min(1, rms * 6), level * 0.85);
      setLevel(level);
      if (now - lastReport > 125) { lastReport = now; call('OnLevel', level); }
      frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
  }

  // ---------- STT: Web Speech ----------
  function startRecognition() {
    const Recognition = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!Recognition) { call('OnSttError', 'unsupported'); return; }

    let lastChange = 0;
    const r = new Recognition();
    r.lang = lang;
    r.continuous = true;
    r.interimResults = true;
    r.onresult = e => {
      let interim = '';
      for (let i = e.resultIndex; i < e.results.length; i++) {
        const result = e.results[i];
        const text = result[0].transcript;
        if (result.isFinal) call('OnFinal', text, lastChange ? performance.now() - lastChange : 0);
        else interim += text;
      }
      if (interim) { lastChange = performance.now(); call('OnInterim', interim); }
    };
    r.onerror = e => {
      if (e.error === 'no-speech' || e.error === 'aborted') return;
      wantRecognition = false;
      call('OnSttError', e.error);
    };
    // The service ends sessions after silence; restart while the mic is on.
    r.onend = () => { if (wantRecognition && recognition === r) setTimeout(() => wantRecognition && recognition === r && r.start(), 200); };
    recognition = r;
    wantRecognition = true;
    r.start();
  }

  // ---------- STT: voice-activity recorder, 16 kHz WAV for Gemini ----------
  function startRecorder(source) {
    const SIZE = 1024;                 // 64 ms per block
    const PREROLL = 6, END_SILENCE = 14, MAX_BLOCKS = 470, MIN_VOICED = 5;
    let pre = [], blocks = [], talking = false, loud = 0, quiet = 0, voiced = 0;

    recorder = ctx.createScriptProcessor(SIZE, 1, 1);
    recorder.onaudioprocess = e => {
      const block = new Float32Array(e.inputBuffer.getChannelData(0));
      const rms = Math.sqrt(block.reduce((s, x) => s + x * x, 0) / block.length);
      const speaking = speechSynthesis.speaking;
      if (speaking && !bargeIn) { pre = []; blocks = []; talking = false; loud = 0; return; }
      // Demand a much louder voice while PULOT talks so the speakers do not interrupt it.
      const isVoice = rms > (speaking ? 0.08 : 0.02);

      if (!talking) {
        pre.push(block);
        if (pre.length > PREROLL) pre.shift();
        loud = isVoice ? loud + 1 : 0;
        if (loud < 3) return;
        talking = true; blocks = pre.slice(); voiced = loud; quiet = 0;
        call('OnSpeechStart');
        return;
      }
      blocks.push(block);
      if (rms > 0.015) { quiet = 0; voiced++; } else quiet++;
      if (quiet < END_SILENCE && blocks.length < MAX_BLOCKS) return;

      if (voiced >= MIN_VOICED) call('OnUtterance', toWavBase64(blocks));
      talking = false; pre = []; blocks = []; loud = 0;
    };
    source.connect(recorder);
    recorder.connect(ctx.destination);   // required for processing; output stays silent
  }

  function toWavBase64(blocks) {
    const samples = blocks.reduce((n, b) => n + b.length, 0);
    const view = new DataView(new ArrayBuffer(44 + samples * 2));
    const ascii = (at, s) => [...s].forEach((c, i) => view.setUint8(at + i, c.charCodeAt(0)));
    ascii(0, 'RIFF'); view.setUint32(4, 36 + samples * 2, true); ascii(8, 'WAVEfmt ');
    view.setUint32(16, 16, true); view.setUint16(20, 1, true); view.setUint16(22, 1, true);
    view.setUint32(24, RATE, true); view.setUint32(28, RATE * 2, true);
    view.setUint16(32, 2, true); view.setUint16(34, 16, true);
    ascii(36, 'data'); view.setUint32(40, samples * 2, true);
    let at = 44;
    for (const b of blocks) for (const x of b) { view.setInt16(at, Math.max(-1, Math.min(1, x)) * 0x7fff, true); at += 2; }
    const bytes = new Uint8Array(view.buffer);
    let binary = '';
    for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    return btoa(binary);
  }

  // ---------- TTS queue ----------
  const queued = new Set();   // also keeps utterances from being garbage-collected before onend
  let waiters = [];

  function settle() {
    if (queued.size) return;
    waiters.forEach(resolve => resolve());
    waiters = [];
  }

  function speak(text, rate, pitch, voiceName) {
    const u = new SpeechSynthesisUtterance(text);
    u.rate = rate;
    u.pitch = pitch;
    const voices = speechSynthesis.getVoices();
    const voice = voices.find(v => v.name === voiceName)
      || voices.find(v => /^(fil|tl)/i.test(v.lang))
      || voices.find(v => v.lang === 'en-PH');
    if (voice) { u.voice = voice; u.lang = voice.lang; }
    u.onend = u.onerror = () => { queued.delete(u); settle(); };
    queued.add(u);
    speechSynthesis.speak(u);
  }

  function cancelSpeech() {
    queued.clear();
    speechSynthesis.cancel();
    settle();
  }

  const waitForSpeech = () => new Promise(resolve => { waiters.push(resolve); settle(); });

  const getVoices = () => new Promise(resolve => {
    const list = () => speechSynthesis.getVoices().map(v => v.name);
    if (list().length) return resolve(list());
    speechSynthesis.addEventListener('voiceschanged', () => resolve(list()), { once: true });
    setTimeout(() => resolve(list()), 1500);
  });

  // ---------- SFX ----------
  const playSfx = name => new Promise(resolve => {
    const audio = new Audio(`sfx/${name}.wav`);
    audio.volume = 0.6;
    audio.onended = audio.onerror = () => resolve();
    audio.play().catch(() => resolve());
    setTimeout(resolve, 1500);
  });

  // ---------- keyboard + transcript ----------
  const typing = e => e.target.closest('input, select, textarea');
  function init(ref) {
    dotnet = ref;
    document.addEventListener('keydown', e => {
      if (e.code !== 'Space' || typing(e) || document.querySelector('[data-modal]')) return;
      e.preventDefault();
      if (!e.repeat) call('OnSpace');
    }, true);
    document.addEventListener('keyup', e => { if (e.code === 'Space' && !typing(e)) e.preventDefault(); }, true);
  }

  const scrollToEnd = el => { if (el) el.scrollTop = el.scrollHeight; };

  return { init, startMic, stopMic, speak, cancelSpeech, waitForSpeech, getVoices, playSfx, scrollToEnd };
})();
