import test from 'node:test';
import assert from 'node:assert/strict';
import { LANGS, STRINGS, getLang, setLang, t, pluralForm, tp, numLocale } from '../js/i18n.js';

const placeholders = str => [...new Set([...String(str).matchAll(/\{(\d+)\}/g)].map(m => m[1]))].sort();

test('i18n dictionaries: en and ru have identical keys, non-empty strings, and matching placeholders', () => {
  assert.deepEqual([...LANGS].sort(), ['en', 'ru']);
  const enKeys = Object.keys(STRINGS.en).sort();
  const ruKeys = Object.keys(STRINGS.ru).sort();
  assert.deepEqual(ruKeys, enKeys);

  for (const key of enKeys) {
    const enVal = STRINGS.en[key];
    const ruVal = STRINGS.ru[key];
    assert.equal(typeof enVal, 'string', `${key} (en) must be string`);
    assert.equal(typeof ruVal, 'string', `${key} (ru) must be string`);
    assert.ok(enVal.trim().length > 0, `${key} (en) must be non-empty`);
    assert.ok(ruVal.trim().length > 0, `${key} (ru) must be non-empty`);
    assert.deepEqual(placeholders(ruVal), placeholders(enVal), `placeholder mismatch on key "${key}"`);
  }
});

test('i18n pluralForm, tp, t interpolation, and numLocale in en and ru', () => {
  const prev = getLang();
  try {
    setLang('en', { persist: false });
    assert.equal(getLang(), 'en');
    assert.equal(numLocale(), 'en-US');
    assert.equal(pluralForm(0), 'many');
    assert.equal(pluralForm(1), 'one');
    assert.equal(pluralForm(2), 'many');
    assert.equal(pluralForm(5), 'many');
    assert.equal(tp('chats.count', 1), '1 chat');
    assert.equal(tp('chats.count', 5), '5 chats');

    assert.equal(setLang('ru', { persist: false }), true);
    assert.equal(getLang(), 'ru');
    assert.equal(numLocale(), 'ru-RU');
    for (const [n, expected] of [[1, 'one'], [2, 'few'], [4, 'few'], [5, 'many'], [11, 'many'], [14, 'many'], [21, 'one'], [22, 'few'], [25, 'many']]) {
      assert.equal(pluralForm(n), expected, `pluralForm(${n}) in ru`);
    }
    assert.equal(tp('chats.count', 1), '1 чат');
    assert.equal(tp('chats.count', 3), '3 чата');
    assert.equal(tp('chats.count', 5), '5 чатов');
    assert.equal(t('pc.toast_offline', 'Workstation'), 'Workstation не в сети');
    assert.equal(setLang('xx', { persist: false }), false);
    assert.equal(getLang(), 'ru');
  } finally {
    setLang(prev || 'en', { persist: false });
  }
});
