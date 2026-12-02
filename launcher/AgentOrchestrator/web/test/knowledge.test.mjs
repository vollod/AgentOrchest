import test from 'node:test';
import assert from 'node:assert/strict';
import { claimMeta, claimRest, safeLink, claimsHead } from '../js/knowledge.js';

test("knowledge: a claim's top line is the PC's: source · date, 'seen' when the date is the fetch's", () => {
  assert.equal(claimMeta({ source: 'HN', published: '2026-11-30T10:00:00Z', date_source: 'feed' }), 'HN · 2026-11-30');
  assert.equal(claimMeta({ source: 'HN', published: '2026-11-30', date_source: 'fetched' }), 'HN · seen 2026-11-30');
});

test('knowledge: the text drops the title the engine put in front', () => {
  assert.equal(claimRest({ title: 'Big news', text: 'Big news: the summary' }), 'the summary');
  assert.equal(claimRest({ title: 'Big news', text: 'Big news' }), '');
  assert.equal(claimRest({ text: 'only text' }), 'only text');
});

test('knowledge: only an http(s) link opens', () => {
  assert.equal(safeLink('https://example.com/a'), 'https://example.com/a');
  assert.equal(safeLink('javascript:alert(1)'), null);
  assert.equal(safeLink('not a url'), null);
});

test("knowledge: the claims heading names the search, as the PC's", () => {
  assert.equal(claimsHead(''), 'CLAIMS, NEWEST FIRST');
  assert.equal(claimsHead('llama cpp'), 'CLAIMS MATCHING "LLAMA CPP"');
});
