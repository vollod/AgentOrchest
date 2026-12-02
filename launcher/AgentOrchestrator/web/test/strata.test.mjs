import test from 'node:test';
import assert from 'node:assert/strict';
import { label, pollEvery, contextText } from '../js/strata.js';

test("strata: the button's words follow the PC's sidebar button", () => {
  assert.equal(label('off'), 'Start Strata');
  assert.equal(label('starting', 0), 'Starting Strata… 0:00');
  assert.equal(label('starting', 75), 'Starting Strata… 1:15');
  assert.equal(label('running'), 'Stop Strata');
  assert.equal(label(undefined), 'Start Strata');
});

test('strata: the PC is asked every 2 s while starting, else every 10 s', () => {
  assert.equal(pollEvery('starting'), 2);
  assert.equal(pollEvery('running'), 10);
  assert.equal(pollEvery('off'), 10);
});

test("strata: the Context sizes read as the PC's window shows them", () => {
  assert.deepEqual([131072, 163840, 196608, 262144].map(contextText), ['128k', '160k', '192k', '256k']);
});
