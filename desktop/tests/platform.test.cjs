'use strict';

const assert = require('node:assert/strict');
const { existsSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const { createRequire } = require('node:module');
const { tmpdir } = require('node:os');
const vm = require('node:vm');
const { openAppLock } = require('../src/app-lock.cjs');
const { openSettings } = require('../src/settings.cjs');

const engine = 'AppleWebKit/537.36 (KHTML, like Gecko)';
const browser = 'Chrome/154.0.8113.42 Safari/537.36';

test('macOS Instagram normalizes the Ferdium Apple macOS case without pinning Chromium', () => {
  const { normalizeInstagramUserAgent } = require('../src/platform.cjs');
  assert.equal(normalizeInstagramUserAgent(
    'Mozilla/5.0 (Macintosh; Apple macOS 26.1) ' + engine
      + ' OnlyDM/0.1.0-beta.7 Chrome/154.0.8113.42 Electron/45.3.1 Safari/537.36', 'darwin'),
  'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ' + engine + ' ' + browser);
});

test('macOS strips both the product and existing package tokens and is idempotent', () => {
  const { normalizeInstagramUserAgent } = require('../src/platform.cjs');
  const expected = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ' + engine + ' ' + browser;
  for (const name of ['OnlyDM', 'onlydm-linux']) {
    const input = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ' + engine
      + ' ' + name + '/0.1.0-beta.7 Chrome/154.0.8113.42 Electron/45.3.1 Safari/537.36';
    assert.equal(normalizeInstagramUserAgent(input, 'darwin'), expected);
  }
  assert.equal(normalizeInstagramUserAgent(expected, 'darwin'), expected);
});

test('macOS normalization preserves other platform and product tokens', () => {
  const { normalizeInstagramUserAgent } = require('../src/platform.cjs');
  const input = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 14_7_1) ' + engine
    + ' OnlyDM/1.2.3 Chrome/160.2.3.4 Electron/50.0.0 Safari/537.36 OtherElectron/2.0';
  assert.equal(normalizeInstagramUserAgent(input, 'darwin'),
    'Mozilla/5.0 (Macintosh; Intel Mac OS X 14_7_1) ' + engine
    + ' Chrome/160.2.3.4 Safari/537.36 OtherElectron/2.0');
});

test('Ubuntu browser User-Agent is byte-for-byte unchanged', () => {
  const { normalizeInstagramUserAgent } = require('../src/platform.cjs');
  const input = 'Mozilla/5.0 (X11; Linux x86_64) ' + engine
    + ' onlydm-linux/0.1.0-beta.7  Chrome/154.0.8113.42 Electron/45.3.1 Safari/537.36';
  assert.equal(normalizeInstagramUserAgent(input, 'linux'), input);
});

test('macOS leaves BrowserWindow icon to the application bundle', () => {
  const { windowIcon } = require('../src/platform.cjs');
  for (const isPackaged of [true, false]) {
    assert.equal(windowIcon({ isPackaged, platform: 'darwin' }), undefined);
  }
});

test('Ubuntu retains its installed pixmap and development source icon paths', () => {
  const { windowIcon } = require('../src/platform.cjs');
  assert.equal(windowIcon({ isPackaged: true, platform: 'linux' }), '/usr/share/pixmaps/onlydm.png');
  const development = path.join(__dirname, '..', '..', 'src', 'OnlyDM', 'Assets', 'OnlyDM.png');
  assert.equal(windowIcon({ isPackaged: false, platform: 'linux' }), development);
  assert.ok(existsSync(development), 'the shared development PNG exists');
});

function appHost(t, platform, { tray = false } = {}) {
  const root = fs.mkdtempSync(path.join(tmpdir(), 'onlydm-platform-test-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  fs.writeFileSync(path.join(root, 'profiles.json'), JSON.stringify({
    activeProfileId: 'default',
    profiles: [{ id: 'default' }, { id: '1234567890abcdef1234567890abcdef' }],
  }));
  const originalUA = 'Mozilla/5.0 (Macintosh; Apple macOS 26.1) ' + engine
    + ' onlydm-linux/0.1.0-beta.7 Chrome/154.0.8113.42 Electron/45.3.1 Safari/537.36';
  const sessions = new Map();
  const views = [];
  const notificationOperations = [];
  const ipcMain = new EventEmitter();
  const windows = [];

  class Contents extends EventEmitter {
    constructor(instagram) {
      super();
      this.session = instagram;
      this.userAgent = instagram?.getUserAgent();
      this.href = '';
      this.destroyed = false;
      this.mainFrame = {};
      this.invocations = new Map();
      this.ipc = { handle: (channel, handler) => {
        assert.ok(!this.invocations.has(channel), 'duplicate handler in one WebContents');
        this.invocations.set(channel, handler);
      } };
    }
    isDestroyed() { return this.destroyed; }
    close() { this.destroyed = true; this.invocations.clear(); this.emit('destroyed'); }
    setWindowOpenHandler() {}
    getURL() { return this.href; }
    async loadURL(href) { this.href = href; }
    send() {}
    focus() {}
  }
  class View {
    constructor({ webPreferences }) {
      this.webPreferences = webPreferences;
      this.webContents = new Contents(webPreferences.session);
      this.visible = false;
      views.push(this);
    }
    setBounds() {}
    setVisible(visible) { this.visible = visible; }
    getVisible() { return this.visible; }
  }
  class Window extends EventEmitter {
    constructor(options) {
      super();
      this.options = options;
      this.webContents = new Contents();
      this.children = [];
      this.contentView = {
        addChildView: view => this.children.push(view),
        removeChildView: view => { if (this.children.includes(view)) this.children.splice(this.children.indexOf(view), 1); },
      };
      this.menuRemoved = false;
      windows.push(this);
    }
    removeMenu() { this.menuRemoved = true; }
    getContentBounds() { return { width: 390, height: 720 }; }
    async loadFile() {}
    show() { this.visible = true; }
    hide() { this.visible = false; }
    showInactive() { this.show(); }
    focus() {}
    isVisible() { return this.visible === true; }
    isMinimized() { return false; }
    setBackgroundColor() {}
    setTitle() {}
    setTitleBarOverlay() {}
    isDestroyed() { return this.destroyed === true; }
    close() { this.destroyed = true; this.webContents.close(); this.emit('closed'); }
  }
  const electron = {
    app: { getLocale: () => 'en', getPath: () => root, getVersion: () => '1.1.8', isPackaged: true },
    BrowserWindow: Window,
    WebContentsView: View,
    ipcMain,
    Notification: {
      removeAll: () => notificationOperations.push('all'),
      removeGroup: group => notificationOperations.push(group),
    },
    nativeTheme: Object.assign(new EventEmitter(), { shouldUseDarkColors: false }),
    session: {
      fromPartition(partition) {
        if (!sessions.has(partition)) {
          const instagram = new EventEmitter();
          let userAgent = originalUA;
          Object.assign(instagram, {
            getUserAgent: () => userAgent,
            setUserAgent: value => { userAgent = value; },
            setPermissionCheckHandler: handler => { instagram.checkPermission = handler; },
            setPermissionRequestHandler: handler => { instagram.requestPermission = handler; },
          });
          sessions.set(partition, instagram);
        }
        return sessions.get(partition);
      },
    },
  };
  if (tray) {
    const image = { isEmpty: () => false, resize: () => image, setTemplateImage() {} };
    electron.nativeImage = { createFromPath: () => image };
    electron.Menu = { buildFromTemplate: items => items };
    electron.Tray = class extends EventEmitter {
      isDestroyed() { return this.destroyed === true; }
      setToolTip() {}
      setContextMenu() {}
      destroy() { this.destroyed = true; }
    };
  }
  function load(filename) {
    const realRequire = createRequire(filename);
    const module = { exports: {} };
    vm.runInNewContext(fs.readFileSync(filename, 'utf8'), {
      module, __dirname: path.dirname(filename), process: { platform, resourcesPath: root },
      setTimeout, clearTimeout, clearInterval, queueMicrotask, URL, console,
      require(id) {
        if (id === 'electron') return electron;
        if (id === './updates.cjs') return { createUpdater: () => null };
        if (['./platform.cjs', './background-inboxes.cjs', './calls.cjs', './tray.cjs', './chat-window.cjs'].includes(id))
          return load(path.join(path.dirname(filename), id));
        if (id === 'node:fs') return {
          ...fs,
          readFileSync(file, ...args) {
            return path.basename(path.dirname(file)) === 'generated' ? '' : fs.readFileSync(file, ...args);
          },
        };
        return realRequire(id);
      },
    }, { filename });
    return module.exports;
  }
  return { ...load(path.join(__dirname, '../src/app.cjs')), root, views, sessions, ipcMain, windows, originalUA,
    notificationOperations };
}

for (const platform of ['darwin', 'linux', 'win32']) {
  test(platform + ' starts in tray only when there is no configured PIN', async t => {
    const h = appHost(t, platform, { tray: true });
    assert.equal(openSettings(h.root).setPreference('startInTray', true), true);
    const withoutPin = await h.createOnlyDM();
    try {
      assert.equal(withoutPin.hasTray, true);
      assert.equal(withoutPin.hideAtStartup, true);
      assert.equal(withoutPin.window.isVisible(), false);
    } finally {
      withoutPin.window.close();
    }

    assert.equal(await openAppLock(h.root).submit('create', '0123', '0123'), 'ok');
    const controller = await h.createOnlyDM();
    const { window } = controller;
    t.after(() => window.close());
    assert.equal(controller.hasTray, true);
    assert.equal(window.isVisible(), false, 'wait for the PIN screen to paint');
    assert.deepEqual(window.children, []);
    const sender = window.webContents;
    h.ipcMain.emit('onlydm:lock-ready', { sender, senderFrame: sender.mainFrame }, 0);
    assert.equal(window.isVisible(), true, 'a cold start must show the PIN screen without tray activation');
    assert.equal(controller.hideAtStartup, false);
    assert.deepEqual(window.children, [], 'keep the inbox detached until unlock');
  });
}

test('macOS without a tray gates startup, main-frame PIN IPC and Cmd+L', async t => {
  const h = appHost(t, 'darwin');
  assert.equal(openSettings(h.root).setPreference('startInTray', true), true);
  assert.equal(await openAppLock(h.root).submit('create', '0123', '0123'), 'ok');
  const controller = await h.createOnlyDM();
  const { window, inbox } = controller;
  t.after(() => window.close());
  assert.equal(controller.hasTray, false);
  const from = sender => ({ sender, senderFrame: sender.mainFrame });
  const shell = from(window.webContents);
  const guest = from(inbox.webContents);
  const submit = window.webContents.invocations.get('onlydm:submit-pin');
  assert.equal(inbox.webContents.invocations.has('onlydm:submit-pin'), false);
  h.ipcMain.emit('onlydm:lock-ready', guest, 0);
  assert.equal(window.isVisible(), false, 'a guest cannot reveal the shell');
  assert.deepEqual(window.children, []);
  assert.equal(await submit(shell, 'unlock', '0123'), 'denied', 'wait for the local PIN screen');
  h.ipcMain.emit('onlydm:lock-ready', shell, 0);
  assert.equal(window.isVisible(), true);
  assert.equal(await submit(guest, 'unlock', '0123'), 'denied');
  assert.equal(await submit({ sender: shell.sender, senderFrame: {} }, 'unlock', '0123'), 'denied');
  assert.equal(await submit(shell, 'unlock', '0123'), 'ok');
  assert.deepEqual(window.children, [inbox]);
  assert.deepEqual(h.notificationOperations, ['all', 'onlydm-app-lock']);

  let intercepted = 0;
  const event = { preventDefault() { intercepted++; } };
  window.webContents.emit('before-input-event', event, { type: 'keyDown', key: 'L', control: true });
  assert.equal(intercepted, 0);
  inbox.webContents.emit('before-input-event', event, { type: 'keyDown', key: 'L', meta: true });
  assert.equal(intercepted, 1);
  assert.equal(window.isVisible(), false);
  assert.deepEqual(window.children, []);
  h.ipcMain.emit('onlydm:lock-ready', shell, 0);
  assert.equal(window.isVisible(), false, 'a stale paint event cannot reveal the window');
  h.ipcMain.emit('onlydm:lock-ready', shell, 1);
  assert.equal(window.isVisible(), true);
  assert.deepEqual(h.notificationOperations, ['all', 'onlydm-app-lock', 'all']);
});

test('macOS foreground and background views share the normalized session UA before loading', async t => {
  const h = appHost(t, 'darwin');
  const controller = await h.createOnlyDM();
  t.after(() => controller.window.close());
  assert.equal(h.views.length, 2, 'one foreground inbox and one background watcher');
  for (const view of h.views) {
    assert.equal(view.webContents.userAgent,
      'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) ' + engine + ' ' + browser);
    assert.equal(view.webPreferences.sandbox, true);
    assert.equal(view.webPreferences.contextIsolation, true);
    assert.equal(view.webPreferences.nodeIntegration, false);
    assert.equal(view.webPreferences.backgroundThrottling, false);
  }
  assert.deepEqual([...h.sessions.keys()].sort(), [
    'persist:onlydm-instagram', 'persist:onlydm-instagram-1234567890abcdef1234567890abcdef',
  ]);
  assert.equal(controller.window.options.icon, undefined);
  assert.equal(controller.window.menuRemoved, false, 'keep the native macOS application menu');
});

test('Ubuntu foreground/background UA and icon stay unchanged and direct fixture close disposes resources', async t => {
  const h = appHost(t, 'linux');
  const controller = await h.createOnlyDM();
  t.after(() => controller.window.close());
  assert.equal(h.views.length, 2);
  for (const view of h.views) assert.equal(view.webContents.userAgent, h.originalUA);
  assert.equal(controller.window.options.icon, '/usr/share/pixmaps/onlydm.png');
  assert.equal(controller.window.menuRemoved, true);
  controller.window.close();
  assert.ok(h.views.every(view => view.webContents.isDestroyed()));
  assert.deepEqual(h.ipcMain.eventNames(), []);
  assert.equal(controller.window.webContents.invocations.size, 0);
  for (const instagram of h.sessions.values()) assert.equal(instagram.listenerCount('will-download'), 0);
});
