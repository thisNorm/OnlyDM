'use strict';

const { randomBytes, randomUUID, scrypt, timingSafeEqual } = require('node:crypto');
const { readFileSync, renameSync, unlinkSync, writeFileSync } = require('node:fs');
const { join } = require('node:path');
const { promisify } = require('node:util');

const derive = promisify(scrypt);
const COST = { N: 2 ** 17, r: 8, p: 1, maxmem: 160 * 1024 * 1024 };
const FAILED_ATTEMPTS = 5;
const WAIT_MS = 30_000;
const PIN_LENGTHS = [4, 6];
const DEFAULT_PIN_LENGTH = 6;
const validPin = (value, length) => typeof value === 'string' && value.length === length && /^[0-9]+$/.test(value);

function validRecord(record) {
  return record?.version === 1 && typeof record.salt === 'string' && /^[0-9a-f]{32}$/.test(record.salt)
    && typeof record.verifier === 'string' && /^[0-9a-f]{64}$/.test(record.verifier)
    && (record.length === undefined || PIN_LENGTHS.includes(record.length))
    && Number.isInteger(record.failures) && record.failures >= 0 && record.failures <= FAILED_ATTEMPTS
    && Number.isSafeInteger(record.retryAt) && record.retryAt >= 0
    && (record.retryAt > 0) === (record.failures === FAILED_ATTEMPTS);
}

function openAppLock(userData, now = Date.now) {
  const file = join(userData, 'app-lock.json');
  let record = null;
  let unavailable = false;
  try {
    const stored = JSON.parse(readFileSync(file, 'utf8'));
    if (validRecord(stored)) record = { length: DEFAULT_PIN_LENGTH, ...stored };
    else unavailable = true;
  } catch (error) {
    unavailable = error.code !== 'ENOENT';
  }
  let locked = !!record || unavailable;
  let busy = false;
  const retryAt = () => record?.retryAt > now() ? record.retryAt : 0;

  function save(next) {
    const temp = file + '.' + randomUUID() + '.tmp';
    let created = false;
    try {
      writeFileSync(temp, JSON.stringify(next) + '\n', { flag: 'wx', mode: 0o600, flush: true });
      created = true;
      renameSync(temp, file);
    } catch (error) {
      if (created || error.code !== 'EEXIST') {
        try { unlinkSync(temp); } catch { /* A failed write may not have created the file. */ }
      }
      throw error;
    }
    record = next;
  }

  async function submit(action, pin, confirmation) {
    if (action === 'create' ? locked || record : action === 'unlock' ? !locked
      : action === 'disable' ? locked || !record : true) return 'denied';
    if (busy) return 'busy';
    if (unavailable) return 'unavailable';
    if (retryAt()) return 'wait';
    const length = action === 'create' ? pin?.length : record.length;
    if (!PIN_LENGTHS.includes(length) || !validPin(pin, length)
        || (action === 'create' && !validPin(confirmation, length))) return 'format';
    if (action === 'create' && pin !== confirmation) return 'mismatch';

    busy = true;
    try {
      if (action === 'create') {
        const salt = randomBytes(16);
        const verifier = await derive(pin, salt, 32, COST);
        save({ version: 1, length, salt: salt.toString('hex'), verifier: verifier.toString('hex'), failures: 0, retryAt: 0 });
        return 'ok';
      }
      const candidate = await derive(pin, Buffer.from(record.salt, 'hex'), 32, COST);
      const matches = timingSafeEqual(candidate, Buffer.from(record.verifier, 'hex'));
      // A lock requested from the tray or keyboard takes priority over a pending disable.
      if (action === 'disable' && locked) return 'denied';
      if (!matches) {
        const failures = (record.retryAt ? 0 : record.failures) + 1;
        record = { ...record, failures, retryAt: failures === FAILED_ATTEMPTS ? now() + WAIT_MS : 0 };
        save(record);
        return retryAt() ? 'wait' : 'incorrect';
      }
      if (action === 'disable') {
        unlinkSync(file);
        record = null;
      } else {
        if (record.failures) save({ ...record, failures: 0, retryAt: 0 });
        locked = false;
      }
      return 'ok';
    } catch {
      return 'unavailable';
    } finally {
      busy = false;
    }
  }

  return {
    get enabled() { return !!record || unavailable; },
    get locked() { return locked; },
    get length() { return record?.length ?? DEFAULT_PIN_LENGTH; },
    get retryAt() { return retryAt(); },
    lock() {
      if (!record || locked) return false;
      locked = true;
      return true;
    },
    submit,
  };
}

module.exports = { openAppLock };
