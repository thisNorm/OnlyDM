'use strict';

require('./fixture-runtime.cjs');

const assert = require('node:assert/strict');
const { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { basename, join } = require('node:path');
const { setTimeout: delay } = require('node:timers/promises');
const { app, BrowserWindow, Notification, Tray, webContents } = require('electron');
const { createOnlyDM } = require('../src/app.cjs');
const { openSettings } = require('../src/settings.cjs');

const root = mkdtempSync(join(tmpdir(), 'onlydm-app-lock-smoke-'));
const pinFile = join(root, 'app-lock.json');
const secondId = '1234567890abcdef1234567890abcdef';
const origin = 'https://www.instagram.com';
const roomHref = origin + '/direct/t/101/';
const avatar = 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7';
const sessions = new Map();
const notices = [];
let trayMenu;
let fixtureLanguage = 'en';
let phase = 'initializing';

app.setPath('userData', root);
app.setPath('sessionData', root);
app.commandLine.appendSwitch('disable-background-networking');
app.commandLine.appendSwitch('host-resolver-rules', 'MAP * ~NOTFOUND');
app.on('window-all-closed', () => {});
app.once('quit', () => { try { rmSync(root, { recursive: true, force: true }); } catch {} });
writeFileSync(join(root, 'settings.json'), JSON.stringify({ language: 'en', chatTheme: 'light' }));
writeFileSync(join(root, 'profiles.json'), JSON.stringify({
  activeProfileId: 'default',
  profiles: [{ id: 'default', handle: 'fixture_main' }, { id: secondId, handle: 'fixture_alternate' }],
}));

// Run the app's native notification path with a fixture display boundary.
Notification.isSupported = () => true;
Notification.prototype.show = function () {
  notices.push({ notification: this, title: this.title, body: this.body, click: this.listeners('click')[0], closed: false });
};
Notification.prototype.close = function () {
  notices.find(item => item.notification === this).closed = true;
};
const setContextMenu = Tray.prototype.setContextMenu;
Tray.prototype.setContextMenu = function (menu) {
  setContextMenu.call(this, menu);
  trayMenu = menu;
};

app.on('session-created', created => {
  const base = basename(created.storagePath || '');
  const fixture = /^onlydm-instagram(?:-[a-f0-9]{32})?$/.test(base);
  created.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*'] }, ({ url }, done) =>
    done({ cancel: !fixture || new URL(url).origin !== origin }));
  if (!fixture) return;
  const handle = base === 'onlydm-instagram' ? 'fixture_main' : 'fixture_alternate';
  sessions.set(created, handle);
  const html = body => new Response('<!doctype html><html lang="' + fixtureLanguage
    + '"><meta charset="utf-8"><link rel="icon" href="data:,">' + body, {
    headers: { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' },
  });
  function row(id, title) {
    return '<div role="button" tabindex="0" style="height:72px;width:300px">'
      + '<img width="40" height="40" src="' + avatar + '"><a href="/direct/t/' + id + '/"><span title="' + title
      + '" style="font-weight:600">' + title + '</span></a><span id="preview-' + id + '">Fixture history</span>'
      + '<time>1h</time></div>';
  }
  created.protocol.handle('https', request => {
    if (request.method !== 'GET') return Response.error();
    const route = new URL(request.url).pathname;
    if (route === '/direct/inbox/') return html('<nav><a href="/' + handle + '/">Profile</a></nav><main>'
      + row('101', 'Fixture room') + row('202', 'Fixture sender') + '</main>');
    if (route === '/direct/t/101/') return html('<main><section><div data-pagelet="IGDMessagesList"><p>Synthetic conversation</p>'
      + '</div><form><textarea id="fixture-draft" aria-label="Message"></textarea></form></section></main>');
    if (route === '/call/') return html('<p>Synthetic call without media</p>');
    return new Response('', { status: 404 });
  });
});

async function waitFor(label, predicate) {
  phase = label;
  const deadline = Date.now() + 10_000;
  while (Date.now() < deadline) {
    if (await predicate()) return;
    await delay(50);
  }
  throw new Error('Timed out: ' + label);
}

const text = (contents, selector) => contents.executeJavaScript('document.querySelector(' + JSON.stringify(selector) + ').textContent');
const click = (contents, selector) => contents.executeJavaScript('document.querySelector(' + JSON.stringify(selector) + ').click()');
const js = (contents, code) => contents.executeJavaScript(code);
const post = (contents, message) => contents.executeJavaScriptInIsolatedWorld(1001, [{ code: 'onlydmHost.post(' + JSON.stringify(message) + ')' }]);
const incoming = (contents, id, value) => js(contents, 'document.querySelector("#preview-' + id + '").textContent = ' + JSON.stringify(value));
const isLocked = window => js(window.webContents, 'document.body.dataset.pane === "locked" && !document.querySelector("#lock-panel").hidden');
const submit = (contents, form, pin, confirmation = '') => js(contents, '(() => { const form = document.querySelector(' + JSON.stringify(form)
  + '); form.elements.pin.value = ' + JSON.stringify(pin) + '; if (form.elements.confirmation) form.elements.confirmation.value = '
  + JSON.stringify(confirmation) + '; form.requestSubmit(); })()');
const openRoom = (inbox, href = roomHref) => post(inbox, { type: 'request-open', href, key: href, title: 'Fixture room' });
const alternateInbox = () => webContents.getAllWebContents().find(contents => sessions.get(contents.session) === 'fixture_alternate'
  && contents.getURL() === origin + '/direct/inbox/');
async function settings(controller) {
  await click(controller.window.webContents, '#settings');
  await waitFor('settings dialog', () => controller.settingsContents && js(controller.settingsContents, 'document.querySelector("#settings-dialog").open'));
  return controller.settingsContents;
}

function contrast(foreground, background) {
  const luminance = css => css.match(/\d+/g).slice(0, 3).map(Number).map(channel => {
    const srgb = channel / 255;
    return srgb <= .04045 ? srgb / 12.92 : ((srgb + .055) / 1.055) ** 2.4;
  }).reduce((sum, channel, index) => sum + channel * [.2126, .7152, .0722][index], 0);
  const values = [luminance(foreground), luminance(background)].sort((a, b) => b - a);
  return (values[0] + .05) / (values[1] + .05);
}

async function checkAppearance(window, lang, heading, label, surface) {
  const ui = await js(window.webContents, `(() => {
    const field = document.querySelector('#unlock-pin');
    const button = document.querySelector('#unlock-submit');
    return { lang: document.documentElement.lang, heading: document.querySelector('#lock-heading').textContent,
      label: field.labels[0].textContent, header: getComputedStyle(document.querySelector('header')).display,
      focused: document.activeElement.id, surface: getComputedStyle(document.body).backgroundColor,
      text: getComputedStyle(document.querySelector('#lock-heading')).color,
      border: getComputedStyle(field).borderTopColor, ring: getComputedStyle(field).outlineColor,
      buttonText: getComputedStyle(button).color, buttonBackground: getComputedStyle(button).backgroundColor };
  })()`);
  assert.deepEqual([ui.lang, ui.heading, ui.label, ui.surface, ui.header, ui.focused],
    [lang, heading, label, surface, 'none', 'unlock-pin']);
  assert.ok(contrast(ui.text, ui.surface) >= 4.5, 'lock title contrast');
  assert.ok(contrast(ui.border, ui.surface) >= 3, 'PIN field boundary contrast');
  assert.ok(contrast(ui.ring, ui.surface) >= 3, 'PIN focus indicator contrast');
  assert.ok(contrast(ui.buttonText, ui.buttonBackground) >= 4.5, 'unlock button contrast');
}

async function shortcut(window, contents) {
  if (process.platform === 'darwin') app.focus({ steal: true });
  window.focus();
  contents.focus();
  await delay(80);
  contents.sendInputEvent({ type: 'keyDown', keyCode: 'L', modifiers: [process.platform === 'darwin' ? 'meta' : 'control'] });
}

async function checkInbox(controller) {
  await waitFor('active inbox and installed projection', () => controller.inbox.getVisible()
    && js(controller.inbox.webContents, 'document.querySelectorAll(".onlydm-thread-row").length === 2'));
}

async function exercise() {
  await app.whenReady();
  let controller = await createOnlyDM();
  await checkInbox(controller);
  const { window, inbox: activeView } = controller;
  const shell = window.webContents;
  const inbox = activeView.webContents;
  await waitFor('inactive inbox fixture baseline', () => alternateInbox()?.executeJavaScript("!!document.querySelector('#preview-202')"));
  const alternate = alternateInbox();
  const baseline = async () => alternate.executeJavaScriptInIsolatedWorld(1001, [{
    code: 'typeof window.__onlydmInboxRerun === "function" && window.__onlydmInboxRerun() && performance.now()',
  }]);
  let seededAt;
  await waitFor('inactive projection seeds its baseline', async () => seededAt = await baseline());

  const prefs = await settings(controller);
  assert.match(await text(prefs, '#notification-preview-help'), /sender or chat name/);
  await click(prefs, '#notification-preview-enabled');
  await waitFor('previews preference saved', () => openSettings(root).notificationPreviewEnabled === false);
  await click(prefs, '#pin-settings-toggle');
  assert.ok(await js(prefs, 'document.querySelector("#pin-length-six").checked'));
  await click(prefs, '#pin-length-four');
  assert.equal(await text(prefs, '#settings-pin-label'), '4-digit PIN');
  await submit(prefs, '#pin-settings-form', '0123', '0124');
  assert.ok(await js(prefs, 'document.activeElement.id === "confirm-pin" && document.activeElement.getAttribute("aria-invalid") === "true"'));
  await submit(prefs, '#pin-settings-form', '0123', '0123');
  await waitFor('four-digit lock saved', () => existsSync(pinFile) && JSON.parse(readFileSync(pinFile)).length === 4);
  await waitFor('English startup override help', async () => (await text(prefs, '#lock-settings-help'))
    .includes(process.platform === 'darwin' ? 'Start in menu bar' : 'Start in tray'));
  await click(prefs, '#settings-close').catch(() => {});
  await waitFor('settings view removed', () => !controller.settingsContents);

  await incoming(inbox, '202', 'Unlocked private text');
  await waitFor('unlocked sender-only notice', () => notices.length === 1);
  const [beforeLock] = notices;
  assert.match(beforeLock.title, /Fixture sender/);
  assert.equal(beforeLock.body, 'A new message has arrived.');
  await openRoom(inbox);
  await waitFor('room ready', () => controller.chatWindow?.isVisible() && controller.chat?.getVisible());
  const room = controller.chatWindow;
  const chatView = controller.chat;
  const chat = chatView.webContents;
  await js(chat, 'document.querySelector("#fixture-draft").value = "Synthetic unsent draft"');
  await js(chat, 'window.open("/call/?fixture=lock") === null');
  await waitFor('synthetic call window', () => BrowserWindow.getAllWindows().some(item => item.getTitle() === 'OnlyDM Call'));
  const call = BrowserWindow.getAllWindows().find(item => item.getTitle() === 'OnlyDM Call');
  await shortcut(room, chat);
  await waitFor('keyboard lock from the chat guest', async () => window.isVisible() && await isLocked(window));
  await checkAppearance(window, 'en', 'OnlyDM is locked', '4-digit PIN', 'rgb(255, 255, 255)');
  assert.equal(beforeLock.closed, true);
  assert.equal(window.getTitle(), 'OnlyDM');
  assert.equal(room.getTitle(), 'OnlyDM');
  assert.equal(room.isVisible(), false);
  assert.equal(call.isDestroyed(), true);
  assert.ok(!window.contentView.children.includes(activeView) && !room.contentView.children.includes(chatView));
  assert.ok(!inbox.isDestroyed() && !chat.isDestroyed() && !alternate.isDestroyed());
  await openRoom(inbox, origin + '/direct/t/202/');
  await js(chat, 'window.open("/call/?fixture=locked") === null');
  beforeLock.click();
  assert.equal(controller.chatWindows.length, 1);
  assert.equal(openSettings(root).notificationPreviewEnabled, false);

  window.hide();
  await incoming(inbox, '202', 'Locked text in the foreground account');
  await waitFor('detached active inbox detects a real fixture DOM update', () => notices.length === 2);
  await waitFor('inactive account finishes its notification baseline', async () => await baseline() - seededAt >= 4_200);
  await incoming(alternate, '202', 'Locked text in the background account');
  await waitFor('inactive inbox detects a real fixture DOM update', () => notices.length === 3);
  const lockedNotices = notices.slice(1);
  for (const notice of lockedNotices) {
    assert.deepEqual([notice.title, notice.body, notice.closed], ['OnlyDM', 'A new message has arrived.', false]);
  }
  lockedNotices[0].notification.emit('show');
  lockedNotices[0].click();
  assert.equal(window.isVisible(), true, 'notification activation reveals only the PIN screen');
  await submit(shell, '#unlock-form', '012345');
  assert.equal(await text(shell, '#unlock-status'), 'Enter exactly 4 digits (0–9).');
  assert.equal(await js(shell, 'document.activeElement.getAttribute("aria-describedby")'), 'unlock-status');
  await submit(shell, '#unlock-form', '0123');
  await checkInbox(controller);
  assert.ok(lockedNotices.every(notice => notice.closed), 'displayed and pending locked notices are withdrawn');
  for (const notice of lockedNotices) notice.click();
  beforeLock.click();
  await delay(650);
  assert.equal(notices.length, 3, 'unlocking and stale clicks must not replay a notification');
  assert.equal(controller.chatWindows.length, 1);
  assert.equal(room.isVisible(), false);
  assert.equal(await text(shell, '#profiles').then(value => value.includes('@fixture_main')), true);
  await incoming(inbox, '202', 'New private text after unlock');
  await waitFor('ordinary sender-only DM after unlock', () => notices.length === 4);
  assert.match(notices.at(-1).title, /Fixture sender/);
  assert.equal(notices.at(-1).body, 'A new message has arrived.');
  await openRoom(inbox);
  await waitFor('same room restored by opening it', () => room.isVisible() && chatView.getVisible());
  assert.equal(await js(chat, 'document.querySelector("#fixture-draft").value'), 'Synthetic unsent draft');

  window.destroy();
  fixtureLanguage = 'ko';
  const saved = openSettings(root);
  assert.equal(saved.setPreference('language', 'ko'), true);
  assert.equal(saved.setPreference('notificationPreviewEnabled', true), true);
  assert.equal(saved.setPreference('startInTray', true), true);
  assert.equal(saved.setWorkMode(true), true);
  assert.equal(saved.setChatTheme('dark', saved.chatColors), true);
  controller = await createOnlyDM();
  await waitFor('four-digit lock returns at startup with Start in tray enabled',
    async () => controller.window.isVisible() && await isLocked(controller.window));
  await checkAppearance(controller.window, 'ko', 'OnlyDM이 잠겨 있습니다', '4자리 PIN', 'rgb(31, 35, 43)');
  assert.ok(!controller.window.contentView.children.includes(controller.inbox));
  const koreanInbox = controller.inbox.webContents;
  await waitFor('cold-locked inbox starts its projection', () => js(koreanInbox, 'document.querySelectorAll(".onlydm-thread-row").length === 2'));
  await incoming(koreanInbox, '202', 'Private fixture content with previews enabled');
  await waitFor('Korean locked DM uses Work mode', () => notices.length === 5);
  assert.equal(notices[4].title, '시스템');
  assert.ok(['점검이 필요합니다.', '처리 대기 중인 항목이 있습니다.', '작업 상태를 확인해 주세요.',
    '새로운 확인 요청이 있습니다.', '다음 점검 일정을 확인해 주세요.'].includes(notices[4].body));
  controller.window.hide();
  notices[4].click();
  assert.equal(controller.window.isVisible(), true);
  assert.equal(await isLocked(controller.window), true);
  assert.equal(controller.chatWindows.length, 0);
  await submit(controller.window.webContents, '#unlock-form', '0123');
  await checkInbox(controller);
  assert.equal(notices[4].closed, true);
  const korean = await settings(controller);
  assert.match(await text(korean, '#lock-settings-help'),
    process.platform === 'darwin' ? /메뉴 막대에서 시작/ : /트레이에서 시작/);
  await click(korean, '#work-mode');
  await waitFor('Work mode off', () => !openSettings(root).workModeEnabled);
  await incoming(koreanInbox, '202', 'New preview after the Korean unlock');
  await waitFor('normal previews resume when enabled', () => notices.length === 6);
  assert.equal(notices[5].body, 'New preview after the Korean unlock');
  assert.match(await text(korean, '#notification-preview-help'), /보낸 사람이나 대화방 이름/);
  await click(korean, '#pin-settings-toggle');
  assert.equal(await text(korean, '#settings-pin-label'), '현재 4자리 PIN');
  await submit(korean, '#pin-settings-form', '1111');
  await waitFor('disable rejects a wrong PIN', async () => await text(korean, '#pin-settings-status') === 'PIN이 올바르지 않습니다.');
  assert.ok(existsSync(pinFile));
  await submit(korean, '#pin-settings-form', '0123');
  await waitFor('current PIN disables protection', () => !existsSync(pinFile));
  await click(korean, '#pin-settings-toggle');
  assert.equal(await text(korean, '#settings-pin-label'), '6자리 PIN');
  await submit(korean, '#pin-settings-form', '654321', '654321');
  await waitFor('six-digit PIN saved', () => existsSync(pinFile) && JSON.parse(readFileSync(pinFile)).length === 6);
  await js(korean, 'window.onlydm.setChatTheme("custom", {background:"#FFFFFF",incoming:"#F0F2F4",outgoing:"#4257C9"},'
    + '{chrome:"#29373F",background:"#183944"})');
  await waitFor('custom appearance saved', () => openSettings(root).chatTheme === 'custom');
  const trayLock = trayMenu?.getMenuItemById('lock');
  if (controller.hasTray) {
    assert.equal(trayLock?.enabled, true);
    trayLock.click(trayLock);
  } else {
    await shortcut(controller.window, korean);
  }
  await waitFor('locking with settings open', async () => controller.window.isVisible() && await isLocked(controller.window));
  assert.equal(controller.settingsContents, undefined);
  await checkAppearance(controller.window, 'ko', 'OnlyDM이 잠겨 있습니다', '6자리 PIN', 'rgb(24, 57, 68)');
  controller.window.destroy();
  console.log('OnlyDM app lock smoke passed on ' + process.platform + ' with Electron ' + process.versions.electron
    + ': PIN setup and restart, guest detachment, drafts, call close, ' + (trayLock ? 'tray and keyboard' : 'keyboard')
    + ', English/Korean, light/dark/custom contrast, both inboxes, notice withdrawal and sender-only previews.');
}

const timedOut = setTimeout(() => finish(new Error('Overall timeout during ' + phase)), 55_000);
function finish(error) {
  clearTimeout(timedOut);
  if (error) console.error('OnlyDM app lock smoke failed during ' + phase + ':', error);
  app.exit(error ? 1 : 0);
}
exercise().then(() => finish(), finish);
