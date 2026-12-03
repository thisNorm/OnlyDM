'use strict';

const assert = require('node:assert/strict');
const { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const test = require('node:test');
const { openAppLock } = require('../src/app-lock.cjs');

function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'onlydm-lock-test-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  return { root, file: join(root, 'app-lock.json') };
}

test('requires four or six ASCII digits, stores a salted verifier, and requires the PIN after restart and to disable', async t => {
  const { root, file } = fixture(t);
  const first = openAppLock(root);
  assert.equal(first.enabled, false);
  assert.equal(first.lock(), false);
  for (const invalid of ['12345', '1234567', '１２３４５６', '123456\n', 123456]) {
    assert.equal(await first.submit('create', invalid, invalid), 'format');
  }
  assert.equal(await first.submit('create', '012345', '012346'), 'mismatch');
  assert.equal(existsSync(file), false);
  assert.equal(await first.submit('create', '012345', '012345'), 'ok');
  assert.equal(first.locked, false);
  const stored = readFileSync(file, 'utf8');
  const { salt, verifier, length, ...legacy } = JSON.parse(stored);
  assert.match(salt, /^[a-f0-9]{32}$/);
  assert.match(verifier, /^[a-f0-9]{64}$/);
  assert.equal(length, 6);
  assert.equal(stored.includes('"012345"'), false);

  writeFileSync(file, JSON.stringify({ salt, verifier, ...legacy }));
  const restarted = openAppLock(root);
  assert.equal(restarted.length, 6, 'verifiers without a stored length still use six digits');
  assert.equal(restarted.locked, true);
  assert.equal(await restarted.submit('disable', '012345'), 'denied');
  assert.equal(await restarted.submit('unlock', '012345'), 'ok');
  assert.equal(await restarted.submit('disable', '000000'), 'incorrect');
  assert.equal(await restarted.submit('disable', '012345'), 'ok');
  assert.equal(existsSync(file), false);
  assert.equal(openAppLock(root).locked, false);
  assert.equal(await restarted.submit('create', '012345', '012345'), 'ok');
  const renewed = JSON.parse(readFileSync(file, 'utf8'));
  assert.notEqual(renewed.salt, salt);
  assert.notEqual(renewed.verifier, verifier);
});

test('a four-digit PIN retains its leading zero and its length after restart', async t => {
  const { root, file } = fixture(t);
  const lock = openAppLock(root);
  assert.equal(await lock.submit('create', '０123', '０123'), 'format');
  assert.equal(await lock.submit('create', '0123', '0123'), 'ok');
  assert.equal(JSON.parse(readFileSync(file, 'utf8')).length, 4);
  const restarted = openAppLock(root);
  assert.equal(restarted.length, 4);
  assert.equal(await restarted.submit('unlock', '012345'), 'format');
  assert.equal(await restarted.submit('unlock', '0123'), 'ok');
  assert.equal(await restarted.submit('disable', '0123'), 'ok');
});

test('serializes verification and enforces five failures and a 30-second wait across restarts', async t => {
  const { root } = fixture(t);
  let time = 100_000;
  const open = () => openAppLock(root, () => time);
  let lock = open();
  assert.equal(await lock.submit('create', '654321', '654321'), 'ok');
  assert.equal(lock.lock(), true);
  const guess = lock.submit('unlock', '000000');
  assert.equal(await lock.submit('unlock', '654321'), 'busy');
  assert.equal(await guess, 'incorrect');
  lock = open();
  for (let attempt = 0; attempt < 3; attempt++) assert.equal(await lock.submit('unlock', '000000'), 'incorrect');
  assert.equal(await lock.submit('unlock', '000000'), 'wait');
  assert.equal(lock.retryAt, time + 30_000);
  lock = open();
  time += 29_999;
  assert.equal(await lock.submit('unlock', '654321'), 'wait');
  time++;
  assert.equal(await lock.submit('unlock', '000000'), 'incorrect');
  assert.equal(await lock.submit('unlock', '654321'), 'ok');
  assert.equal(lock.lock(), true);
  for (let attempt = 0; attempt < 4; attempt++) assert.equal(await lock.submit('unlock', '000000'), 'incorrect');
});

test('a damaged verifier cannot silently turn protection off', async t => {
  const { root, file } = fixture(t);
  writeFileSync(file, '{"verifier":"damaged"}');
  const lock = openAppLock(root);
  assert.equal(lock.enabled, true);
  assert.equal(lock.locked, true);
  assert.equal(await lock.submit('unlock', '123456'), 'unavailable');
  assert.equal(await lock.submit('create', '123456', '123456'), 'denied');
});
