import assert from 'node:assert/strict';

let nextAnimationFrame;
globalThis.requestAnimationFrame = (callback) => { nextAnimationFrame = callback; return 1; };
globalThis.cancelAnimationFrame = () => { };
globalThis.window = globalThis;

class FakeVideoDecoder {
  static instances = [];
  constructor(init) { this.init = init; this.state = 'unconfigured'; this.decodeQueueSize = 0; this.decoded = []; FakeVideoDecoder.instances.push(this); }
  configure(config) { this.config = config; this.state = 'configured'; }
  decode(chunk) { this.decoded.push(chunk); }
  close() { this.state = 'closed'; }
}

class FakeAudioDecoder {
  constructor() { this.state = 'unconfigured'; this.decodeQueueSize = 0; }
  configure(config) { this.config = config; this.state = 'configured'; }
  decode() { }
  close() { this.state = 'closed'; }
}

globalThis.VideoDecoder = FakeVideoDecoder;
globalThis.AudioDecoder = FakeAudioDecoder;
globalThis.EncodedVideoChunk = class { constructor(init) { Object.assign(this, init); } };
globalThis.EncodedAudioChunk = class { constructor(init) { Object.assign(this, init); } };

const { Player } = await import('../../web/js/player.js');

let now = 1000;
const clock = { now: () => now, synced: true };
const canvas = {
  width: 0,
  height: 0,
  getContext: () => ({ drawImage() { } }),
};
const player = new Player(canvas, clock);
assert.equal(typeof nextAnimationFrame, 'function');

function message(kind, timestamp, payload, key = false) {
  const buf = new ArrayBuffer(12 + payload.length);
  const view = new DataView(buf);
  view.setUint8(0, kind);
  view.setUint8(1, key ? 1 : 0);
  view.setFloat64(4, timestamp, true);
  new Uint8Array(buf, 12).set(payload);
  return buf;
}

const codec = new TextEncoder().encode('avc1.42c01f');
const config = new Uint8Array(1 + codec.length + 5 + 4);
config[0] = codec.length;
config.set(codec, 1);
config.set([1, 0x42, 0xc0, 0x1f], 1 + codec.length + 5);
player.onBinary(message(3, 0, config));
assert.equal(player.vdec.state, 'configured');

// While the room is paused at media time 0, only the near-playhead compressed frame is decoded. The future frame
// stays compressed rather than becoming a large VideoFrame or being discarded.
player.setTimeline({ w: 1000, m: 0, r: 0 });
player.onBinary(message(1, 100, new Uint8Array([1]), true));
player.onBinary(message(1, 1000, new Uint8Array([2]), false));
player.render();
assert.equal(player.vdec.decoded.length, 1);
assert.equal(player.vchunks.length, 1);

now = 2000;
player.setTimeline({ w: 1000, m: 0, r: 1.05 });
player.render();
assert.equal(player.vdec.decoded.length, 2);
assert.equal(player.vchunks.length, 0);

// Sync mode never takes private delay, because that would hide a slow viewer from the shared pause policy.
player.setDelays(1000, 5000, 'sync');
player.extra = 0;
player.arrived(player.playhead() - 100);
assert.equal(player.extra, 0);

// ---- Audio: scheduled well ahead, re-timed (not dropped) on a timeline change, drops counted ----

class FakeSource {
  constructor(ctx) { this.ctx = ctx; this.playbackRate = { value: 1 }; this.stopped = false; }
  connect() { }
  start(when, offset) { this.when = when; this.offset = offset; this.ctx.started.push(this); }
  stop() { this.stopped = true; }
}
const actx = {
  state: 'running', currentTime: 10, outputLatency: 0, baseLatency: 0, started: [],
  createBuffer(ch, n, rate) {
    const data = Array.from({ length: ch }, () => new Float32Array(n));
    return { duration: n / rate, getChannelData: (c) => data[c] };
  },
  createBufferSource() { return new FakeSource(this); },
};
player.reset();
player.actx = actx;
player.gain = {};
const audioData = (tsMs) => ({
  numberOfFrames: 960, numberOfChannels: 2, sampleRate: 48000, timestamp: tsMs * 1000,
  copyTo(dst, opts) { dst.fill(opts.planeIndex + 1); },
  close() { },
});

// Media time 0 is 100 ms away; 20 ms chunks for the next 1.5 s: the next ~1 s is handed to WebAudio at once.
now = 5000;
player.setTimeline({ w: 5000, m: -100, r: 1 });
for (let t = 0; t < 1500; t += 20) player.onAudioData(audioData(t));
assert.equal(player.audio[0].buf.getChannelData(1)[0], 2, 'decoded straight into the buffer');
player.scheduleAudio();
assert.ok(actx.started.length >= 45 && actx.started.length <= 47, `scheduled ${actx.started.length} chunks`);
for (let i = 1; i < actx.started.length; i++) {
  assert.ok(Math.abs(actx.started[i].when - actx.started[i - 1].when - 0.02) < 1e-9, 'back to back');
}
assert.equal(player.stats.audioGaps, 0);

// Pause: everything not yet played comes back to the queue instead of being thrown away.
const queued = player.audio.length, scheduled = player.sources.size;
player.setTimeline({ w: 5000, m: -100, r: 0 });
assert.ok(actx.started.every((s) => s.stopped));
assert.equal(player.sources.size, 0);
assert.equal(player.audio.length, queued + scheduled);
player.scheduleAudio();   // paused: nothing plays
assert.equal(player.sources.size, 0);

// Resume 3 s later (context time moved on too): it carries on from where it paused, back to back, no drop counted.
now = 8000; actx.currentTime = 13; actx.started.length = 0;
player.setTimeline({ w: 8000, m: -100, r: 1 });
player.scheduleAudio();
assert.ok(actx.started.length >= 45);
assert.equal(player.audio.length + player.sources.size, queued + scheduled);
assert.equal(player.stats.audioGaps, 0);

// The page stalls for 1.5 s: the queue runs dry, the speaker goes quiet, and that's counted as a drop.
now = 9500; actx.currentTime = 14.5; actx.started.length = 0;
for (let t = 1500; t < 2500; t += 20) player.onAudioData(audioData(t));
player.scheduleAudio();
assert.equal(player.stats.audioGaps, 1);

// A phone's audio clock moves in coarse steps (one per device buffer). That jitter must not read as being out of
// sync: 10 s of playback, ticking at 60 Hz with a clock that only advances every 60 ms, plays back to back.
{
  const t0 = 20000, c0 = 30;
  now = t0;
  actx.currentTime = c0;
  player.reset();
  player.audioMap = NaN;
  player.stats.audioGaps = player.stats.audioResyncs = player.stats.audioUnderruns = 0;
  player.setTimeline({ w: t0, m: 0, r: 1 });
  let fed = 0;
  for (let ms = 0; ms <= 10000; ms += 16) {
    now = t0 + ms;
    actx.currentTime = c0 + Math.floor(ms / 60) * 0.06;
    for (; fed < ms + 1000; fed += 20) player.onAudioData(audioData(fed));   // media arrives ~1 s ahead
    player.scheduleAudio();
  }
  assert.equal(player.stats.audioResyncs, 0, 'no resyncs from clock jitter');
  assert.equal(player.stats.audioUnderruns, 0);
  assert.equal(player.stats.audioGaps, 0);
}

player.close();
console.log('player smoke: ok');
