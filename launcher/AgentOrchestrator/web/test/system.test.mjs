import test from 'node:test';
import assert from 'node:assert/strict';
import { pillText, meters, noGpu, modelText, push, points, HISTORY } from '../js/system.js';

const GB = 2 ** 30;
const full = { cpuPct: 12.4, ramUsed: 4 * GB, ramTotal: 16 * GB, gpuPct: 30, vramUsed: 2 * GB, vramTotal: 8 * GB, gpuTempC: 55.2, model: 'qwen', busy: true };

test("system: a card's rows are the PC's: CPU, RAM, GPU, VRAM, Temp", () => {
  assert.deepEqual(meters(full).map(m => [m.label, m.text]),
    [['CPU', '12%'], ['RAM', '4.0 / 16.0 GB'], ['GPU', '30%'], ['VRAM', '2.0 / 8.0 GB'], ['Temp', '55 °C']]);
  assert.equal(meters(full).find(m => m.label === 'Temp').pct, null);
  assert.equal(modelText(full), 'Model: qwen');
  assert.equal(noGpu(full), false);
});

test('system: no NVIDIA GPU leaves CPU and RAM only; no CPU figure after a gap reads …', () => {
  const plain = { cpuPct: null, ramUsed: GB, ramTotal: 2 * GB, gpuPct: null, vramUsed: null, vramTotal: null, gpuTempC: null, model: null };
  assert.deepEqual(meters(plain).map(m => [m.label, m.text]), [['CPU', '…'], ['RAM', '1.0 / 2.0 GB']]);
  assert.equal(noGpu(plain), true);
  assert.equal(modelText(plain), 'No model loaded');
});

test("system: the status pill reads as the PC's; ok has none", () => {
  assert.equal(pillText('offline'), 'offline or older version');
  assert.equal(pillText('outdated'), 'update to see stats');
  assert.equal(pillText('denied'), 'not your account');
  assert.equal(pillText('connecting'), 'connecting…');
  assert.equal(pillText('ok'), '');
});

test('system: the history keeps 60 s; a round without a CPU figure or not ok adds nothing', () => {
  const hist = [];
  for (let i = 0; i < HISTORY + 5; i++) push(hist, { status: 'ok', now: { cpuPct: i, gpuPct: null } });
  assert.equal(hist.length, HISTORY);
  assert.equal(hist[0].cpu, 5);
  push(hist, { status: 'offline', now: null });
  push(hist, { status: 'ok', now: { cpuPct: null } });
  assert.equal(hist.length, HISTORY);
});

test('system: the sparkline is right-aligned, 0-100 % bottom to top; GPU gaps are skipped', () => {
  const hist = [{ cpu: 0, gpu: null }, { cpu: 100, gpu: 50 }];
  assert.equal(points(hist, x => x.cpu, 290, 44), '280.0,41.0 290.0,3.0');
  assert.equal(points(hist, x => x.gpu, 290, 44), '290.0,22.0');
});
