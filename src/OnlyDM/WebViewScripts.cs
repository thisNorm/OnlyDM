using System.Text.Json;

namespace OnlyDM;

public static class WebViewScripts
{
    private static object InboxPalette(AppThemePalette palette) => new
    {
        accent = palette.Accent,
        accentText = palette.AccentText,
        surface = palette.Surface,
        surfaceAlt = palette.SurfaceAlt,
        text = palette.Text,
        muted = palette.MutedText,
        border = palette.Border,
    };

    private static object ChatPalette(AppThemePalette palette) => new
    {
        dark = palette.IsDark,
        accent = palette.Accent,
        accentText = palette.AccentText,
        surface = palette.Surface,
        surfaceAlt = palette.SurfaceAlt,
        background = palette.ChatBackground,
        incoming = palette.IncomingBubble,
        incomingText = palette.IncomingText,
        outgoing = palette.OutgoingBubble,
        outgoingText = palette.OutgoingText,
        text = palette.Text,
        muted = palette.MutedText,
        border = palette.Border,
    };

    // Repainting by reloading would re-harvest every conversation, so the new palette
    // is pushed into the live projection instead.
    public static string BuildInboxThemeMessage(AppThemePalette palette) =>
        JsonSerializer.Serialize(new { type = "set-theme", palette = InboxPalette(palette) });

    public static string BuildChatThemeMessage(AppThemePalette palette, AppLanguage language = AppLanguage.Auto) =>
        JsonSerializer.Serialize(new { type = "set-theme", palette = ChatPalette(palette), language = AppLanguageChoice.InstagramCode(language) });

    public static string BuildInstagramLanguageScript(AppLanguage language)
    {
        var target = JsonSerializer.Serialize(AppLanguageChoice.InstagramCode(language));
        return $$"""
(() => {
  const target = {{target}};
  const select = Array.from(document.querySelectorAll('select'))
    .find((candidate) => Array.from(candidate.options).some((option) => option.value === target));
  if (!select) return '';
  if (select.value !== target) {
    select.value = target;
    select.dispatchEvent(new Event('input', { bubbles: true }));
    select.dispatchEvent(new Event('change', { bubbles: true }));
  }
  return target;
})()
""";
    }

    public const double InboxZoomFactor = 0.25;

    public static string BuildInboxScript(AppThemePalette palette, AppLanguage language, double zoomFactor = 1, bool notificationsOnly = false)
    {
        var paletteJson = JsonSerializer.Serialize(InboxPalette(palette));
        var localeJson = JsonSerializer.Serialize(AppLanguageChoice.InstagramCode(language));
        var shellScale = (1 / zoomFactor).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var uiJson = JsonSerializer.Serialize(new
        {
            all = AppLanguageChoice.Text(language, "전체", "All"),
            unread = AppLanguageChoice.Text(language, "안읽음", "Unread"),
            loading = AppLanguageChoice.Text(language, "채팅 목록을 불러오는 중입니다.", "Loading conversations."),
            noPreview = AppLanguageChoice.Text(language, "미리보기 없음", "No preview"),
            inboxLabel = AppLanguageChoice.Text(language, "OnlyDM 채팅 목록", "OnlyDM chat list"),
            sentPrefix = AppLanguageChoice.Text(language, "회원님:", "You:"),
            noResults = AppLanguageChoice.Text(language, "검색 결과가 없습니다.", "No results found."),
        });

        return $$"""
(() => {
  // NavigationCompleted can fire more than once per document. Re-running the whole
  // script would leave a second observer and an empty store fighting the first over
  // the same list, which collapses the projected list back to the visible rows.
  if (window.__onlydmInboxRerun) { window.__onlydmInboxRerun(); return; }

  const palette = typeof __onlydmInboxPalette === 'object' && __onlydmInboxPalette || {{paletteJson}};
  const notificationsOnly = {{JsonSerializer.Serialize(notificationsOnly)}};
  const locale = {{localeJson}};
  const ui = {{uiJson}};
  const marker = 'onlydm-inbox-style';
  const shellId = 'OnlyDmShell';
  let currentFilter = '';
  let currentAliases = [];
  let selectedKey = '';
  let snapshotPrimed = false;
  let observer = null;
  let renderTimer = 0;
  let opening = false;
  // A click that arrives while the list is walking back from a conversation used to be
  // dropped without a trace, which is why reopening a room right after leaving it did
  // nothing for a few seconds.
  let queuedOpen = null;
  let sourceHeadRestoreTimer = 0;
  let harvesting = false;
  let reportedCounts = null;
  let reportedOwnProfile = false;
  let accountPanelOpen = false;
  let authenticationShown = false;
  let openingKey = '';
  const PAGE_SIZE = 25;
  let nicknames = {};
  let visibleCount = PAGE_SIZE;
  let unreadOnly = false;
  const threadSnapshot = new Map();
  const threadStore = new Map();
  const notifiedPreview = new Map();
  const sourcePreviewSlots = new WeakMap();
  const readOverride = new Map();
  const sourceOffset = new Map();
  const threadCaches = [threadStore, threadSnapshot, notifiedPreview, readOverride, sourceOffset];

  function post(message) {
    try { window.chrome?.webview?.postMessage(message); } catch (_) { }
  }

  function reportProjectionError(stage, error) {
    const message = String(error?.message || error || 'Unknown projection error');
    post({ type: 'projection-error', stage, message });
  }

  function isDirectPage() {
    return location.pathname.startsWith('/direct');
  }

  function isLoginPage() {
    const path = location.pathname.replace(/\/+$/, '');
    return /^\/(?:accounts\/login|challenge|checkpoint|auth_platform)(?:\/|$)/i.test(path)
      || /^\/accounts\/(?:two_factor|onetap)$/i.test(path);
  }

  function restoreAuthentication() {
    if (!isLoginPage()) return false;
    document.getElementById(shellId)?.remove();
    document.getElementById(marker)?.remove();
    document.getElementById('onlydm-account-style')?.remove();
    for (const node of document.querySelectorAll('.onlydm-source-hidden, .onlydm-account-hidden')) {
      node.classList.remove('onlydm-source-hidden', 'onlydm-account-hidden');
    }
    accountOverlayObserver?.disconnect();
    accountOverlayObserver = null;
    accountHidden.clear();
    accountPanelOpen = false;
    accountPanelOpening = false;
    if (!authenticationShown) {
      authenticationShown = true;
      // A later login may select another account; never carry the old projected list.
      for (const cache of threadCaches) cache.clear();
      identityIndex.clear();
      selectedKey = '';
      reportedCounts = null;
      reportedOwnProfile = false;
      snapshotPrimed = false;
      if (!notificationsOnly) post({ type: 'login-ready' });
    }
    return true;
  }

  // Instagram's inbox rows carry no thread URL: each row is a role="button" div that
  // routes client-side. Rows are identified structurally (avatar image + name span).
  const sourceRowSelector = 'div[role="button"][tabindex="0"]';

  function sourceThreadRows() {
    return Array.from(document.querySelectorAll(sourceRowSelector))
      .filter((row) => !row.closest?.(`#${shellId}`))
      .filter((row) => row.querySelector('img'))
      .filter((row) => {
        const rect = row.getBoundingClientRect();
        return rect.width > 150 && rect.height >= 44 && rect.height <= 160;
      });
  }

  function sourceDiagnostics() {
    return {
      rowButtons: document.querySelectorAll('div[role="button"][tabindex="0"]').length,
      titleSpans: document.querySelectorAll('span[title]').length,
      images: document.querySelectorAll('img').length,
      path: location.pathname,
    };
  }

  function canonicalThreadHref(row) {
    const link = row.querySelector('[href*="/direct/t/"]');
    return canonicalThreadUrl(link?.getAttribute('href') || link?.href);
  }

  function canonicalThreadUrl(raw) {
    if (!raw) return '';
    try {
      const uri = new URL(raw, location.origin);
      const host = uri.hostname.toLowerCase();
      if (uri.protocol !== 'https:' || (host !== 'instagram.com' && host !== 'www.instagram.com')) return '';
      if (!uri.pathname.startsWith('/direct/t/')) return '';
      return uri.origin + uri.pathname.replace(/\/+$/, '');
    } catch (_) {
      return '';
    }
  }

  function threadIdentity(title, avatars) {
    const pictures = avatars.map((source) => {
      try {
        const uri = new URL(source, location.origin);
        // CDN hosts, crop sizes and signed queries change without changing the avatar.
        return /^https?:$/.test(uri.protocol) ? uri.pathname.split('/').pop() : source;
      } catch (_) { return source; }
    }).sort();
    return JSON.stringify([title, ...pictures]);
  }

  function threadKey(href, identity) {
    if (href) return href;
    // Names are not unique. Keep the public row identity compact for the host bridge.
    let hash = 14695981039346656037n;
    for (const char of identity) {
      hash = BigInt.asUintN(64, (hash ^ BigInt(char.codePointAt(0))) * 1099511628211n);
    }
    return 'name:' + hash.toString(16).padStart(16, '0');
  }

  // Compose Hangul for names and text comparisons. Keep the preview body as supplied.
  const JAMO_LEAD = 'ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ';
  const JAMO_VOWEL = 'ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ';
  const JAMO_TAIL = 'ㄱㄲㄳㄴㄵㄶㄷㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅄㅅㅆㅇㅈㅊㅋㅌㅍㅎ';

  // NFC never composes compatibility jamo (U+3130..U+318F), so a display name stored
  // that way stays broken. Only runs where a lead consonant is followed by a vowel,
  // which leaves deliberate consonant/vowel runs such as ㅋㅋㅋ, ㅇㅈ or ㅠㅠ untouched.
  function composeCompatJamo(value) {
    let out = '';
    for (let i = 0; i < value.length;) {
      const lead = JAMO_LEAD.indexOf(value[i]);
      // ''.indexOf('') is 0, so a missing character must be checked explicitly or a
      // trailing consonant would compose with jamo index 0 (ㅋ became 카).
      const vowelChar = value[i + 1];
      const vowel = lead >= 0 && vowelChar ? JAMO_VOWEL.indexOf(vowelChar) : -1;
      if (lead < 0 || vowel < 0) {
        out += value[i];
        i += 1;
        continue;
      }

      // A trailing consonant belongs to the next syllable when a vowel follows it.
      const next = value[i + 2];
      const candidate = next ? JAMO_TAIL.indexOf(next) + 1 : 0;
      const after = value[i + 3];
      const tail = candidate > 0 && (!after || JAMO_VOWEL.indexOf(after) < 0) ? candidate : 0;
      out += String.fromCharCode(0xAC00 + (lead * 21 + vowel) * 28 + tail);
      i += tail > 0 ? 3 : 2;
    }
    return out;
  }

  function nfc(value) {
    try { return composeCompatJamo(String(value || '').normalize('NFC')); } catch (_) { return String(value || ''); }
  }

  function isSeparator(line) {
    return /^[·•・|]+$/.test(line);
  }

  // Not every time label counts minutes. A fresh message reads "지금", and once it
  // aged into "1분" the preview changed underneath us and announced itself again.
  function isTimestamp(line) {
    return /^\d+\s*(초|분|시간|일|주|개월|년|s|m|h|d|w|mo|y)$/i.test(line)
      || /^\d+\s*(초|분|시간|일|주|개월|년)\s*전$/.test(line)
      || /^\d+\s*(seconds?|minutes?|hours?|days?|weeks?|months?|years?)\s+ago$/i.test(line)
      || /^(지금|방금|방금 전|오늘|어제|그저께|now|just now|today|yesterday|day before yesterday)$/i.test(line)
      || /^(오전|오후)\s*\d{1,2}:\d{2}$/.test(line)
      || /^\d{1,2}:\d{2}(\s*(AM|PM))?$/i.test(line)
      || /^\d{1,2}월\s*\d{1,2}일$/.test(line);
  }

  const timeUnits = [
    [/^(?:s|seconds?|초)$/i, '초', 's', 1],
    [/^(?:m|minutes?|분)$/i, '분', 'm', 60],
    [/^(?:h|hours?|시간)$/i, '시간', 'h', 3600],
    [/^(?:d|days?|일)$/i, '일', 'd', 86400],
    [/^(?:w|weeks?|주)$/i, '주', 'w', 604800],
    [/^(?:mo|months?|개월)$/i, '개월', 'mo', 2592000],
    [/^(?:y|years?|년)$/i, '년', 'y', 31536000],
  ];
  const timeLabels = [
    [/^(?:now|just now|지금|방금|방금 전)$/i, '방금', 'now', 0],
    [/^(?:today|오늘)$/i, '오늘', 'Today'],
    [/^(?:yesterday|어제)$/i, '어제', 'Yesterday'],
    [/^(?:day before yesterday|그저께)$/i, '그저께', '2d'],
  ];

  function relativeThreadTime(value) {
    return /^(\d+)\s*([a-z]+?|[가-힣]+?)(?:\s*(?:ago|전))?$/i.exec(value);
  }

  function formatThreadTime(value) {
    const languageColumn = locale === 'ko' ? 1 : 2;
    const amount = relativeThreadTime(value);
    const unit = amount && timeUnits.find(([pattern]) => pattern.test(amount[2]));
    if (unit) return amount[1] + unit[languageColumn];
    return timeLabels.find(([pattern]) => pattern.test(value))?.[languageColumn] ?? value;
  }

  function relativeThreadAge(value) {
    const amount = relativeThreadTime(value);
    const unit = amount && timeUnits.find(([pattern]) => pattern.test(amount[2]));
    if (unit) return Number(amount[1]) * unit[3];
    return timeLabels.find(([pattern]) => pattern.test(value))?.[3] ?? NaN;
  }

  // The source rows are visibility:hidden, so innerText yields nothing. Walk text
  // nodes instead: that is layout independent and keeps DOM order.
  function threadText(row) {
    const walker = document.createTreeWalker(row, NodeFilter.SHOW_TEXT);
    const entries = [];
    while (walker.nextNode()) {
      const node = walker.currentNode;
      // <title> inside an icon is an accessibility label ("소리 끔"), not conversation text.
      if (!node.parentElement?.closest('svg')) entries.push({ node, value: previewComparison(node.textContent) });
    }
    return entries;
  }

  function previewComparison(text) {
    return nfc(text).replace(/\s+/g, ' ').trim();
  }

  function textLines(row) {
    const lines = [];
    for (const { value } of threadText(row)) {
      if (value && !isSeparator(value) && lines[lines.length - 1] !== value) lines.push(value);
    }
    return lines;
  }

  function isInstagramPreviewSlot(node) {
    const leaf = node.parentElement;
    if (leaf?.localName !== 'span' || leaf.childNodes.length !== 1) return false;
    const slot = leaf.parentElement;
    if (slot?.localName !== 'span' || slot.childElementCount !== 1 || !slot.hasAttribute('dir')) return false;
    const frame = slot.parentElement;
    return frame?.localName === 'div' && frame.childElementCount === 2;
  }

  const ownPreviewPrefix = /^(you|회원님)\s*:/i;
  const summaryPattern = /(?:^| )(?:(?:sent|shared) (?<english>an attachment|a photo|a reel|a video|a voice message|a sticker|a gif)|(?<korean>첨부 ?파일|사진|릴스|동영상|음성 메시지|스티커|gif)[을를] (?:보냈습니다|공유했습니다)|(?<like>liked (?:a|your) message|(?:회원님의 |내 )?메시지를 좋아합니다)|(?<reaction>reacted to (?:a|your) message|메시지에 (?:반응했습니다|공감했습니다)))\.?$/i;
  const summaryLabels = new Map([
    [['an attachment', '첨부파일'], '첨부 파일을 보냈습니다.', 'Sent an attachment.'],
    [['a photo', '사진'], '사진을 보냈습니다.', 'Sent a photo.'],
    [['a reel', '릴스'], '릴스를 보냈습니다.', 'Sent a reel.'],
    [['a video', '동영상'], '동영상을 보냈습니다.', 'Sent a video.'],
    [['a voice message', '음성메시지'], '음성 메시지를 보냈습니다.', 'Sent a voice message.'],
    [['a sticker', '스티커'], '스티커를 보냈습니다.', 'Sent a sticker.'],
    [['a gif', 'gif'], 'GIF를 보냈습니다.', 'Sent a GIF.'],
    [['like'], '메시지를 좋아합니다.', 'Liked a message.'],
    [['reaction'], '메시지에 반응했습니다.', 'Reacted to a message.'],
  ].flatMap(([keys, ko, en]) => keys.map(key => [key, { ko, en }])));
  const typingStatus = /^(?:(?:.+\s+is\s+)?typing|(?:.+(?:님\s*[이가]|[이가])\s+)?입력\s*중)\s*(?:\.{3,}|…)?$/i;
  const genericSendStatus = /^(?:(?:you\s+)?sent a message|(?:회원님이\s+)?메시지를 보냈습니다)\.?$/i;
  const unreadBadge = /^(?:unread|안\s*읽음|읽지\s*않음)$/i;
  const unreadCount = /^(?:\d+(?:\s*\+\s*|\s+)(?:new|unread)\s+messages?|\d+\s*개(?:\s*이상)?(?:의)?\s*(?:새|안 읽은|읽지 않은)\s*메시지|(?:새|안 읽은|읽지 않은)\s*메시지\s*\d+\s*개(?:\s*이상)?)\.?$/i;

  function unreadSummaryCount(value) {
    // Instagram can put a capped counter in the same text slot as a real preview.
    if (/\+|이상/.test(value) && unreadCount.test(value)) return value;
    const withoutBadge = value.replace(/^(?:unread|안\s*읽음|읽지\s*않음)[ ·•:-]+|[ ·•:-]+(?:unread|안\s*읽음|읽지\s*않음)\.?$/i, '');
    return withoutBadge !== value && unreadCount.test(withoutBadge) ? withoutBadge : '';
  }

  function formatUnreadCount(count) {
    if (!count) return '';
    const amount = /\d+/.exec(count)[0];
    const capped = /\+|이상/.test(count);
    if (locale === 'ko') return '새 메시지 ' + amount + '개' + (capped ? ' 이상' : '');
    return amount + (capped ? '+' : '') + ' new message' + (amount === '1' && !capped ? '' : 's');
  }

  function isUnreadMetadata({ node, value }, row) {
    if (unreadSummaryCount(value)) return true;
    const countOrBadge = unreadCount.test(value) || unreadBadge.test(value);
    if (countOrBadge && !isInstagramPreviewSlot(node)) return true;
    const element = node.parentElement;
    if (!countOrBadge && !/^(?:read|읽음|new messages|새 메시지)$/i.test(value)) return false;
    const marker = element.closest('[role="status"], [aria-live]');
    return element.getAttribute?.('role') === 'status' || !!marker && marker !== row && row.contains(marker);
  }

  function formatThreadPreview(message, previewKey, unread, { nativeSlot, separateSender, title }) {
    const summary = summaryPattern.exec(previewKey);
    if (summary) {
      const sender = previewKey.slice(0, summary.index);
      const mine = /^(?:you|회원님이?)$/i.test(sender);
      const distinctSender = sender === separateSender;
      const senderIsTitle = title && (sender === title || sender === title + '이' || sender === title + '가');
      const name = distinctSender ? sender : senderIsTitle ? title : sender.replace(/님[이가]$/, '').trimEnd();
      // The inbox also combines a sender and caption into one text node. For
      // unmatched senders in that shape, allow a name token but not a sentence.
      const nameToken = /^[\p{L}\p{M}\p{N}._@-]+$/u.test(name)
        && !/^(?:i|we|he|she|they|it|someone|somebody|anyone|anybody|everyone|everybody|nobody)$/i.test(name);
      const sourceCaption = distinctSender || (nativeSlot && (!sender || mine || name === title || nameToken));
      // Colons introduce message text, and unread "You sent..." can be a received quote.
      if (sourceCaption && !(mine && unread) && !sender.includes(':')) {
        const { english, korean, like } = summary.groups;
        const kind = english?.toLowerCase() ?? korean?.toLowerCase().replaceAll(' ', '')
          ?? (like ? 'like' : 'reaction');
        const label = summaryLabels.get(kind);
        const named = name ? name + ': ' : '';
        const caption = {
          ko: (mine ? '회원님: ' : named) + label.ko,
          en: (mine ? 'You: ' : named) + label.en,
        };
        return { displayPreview: caption[locale], ownPreview: mine, caption };
      }
    }
    const distinctOwnPrefix = /^(?:you|회원님)\s*:$/i.test(separateSender || '');
    const prefix = !unread && (nativeSlot || distinctOwnPrefix) ? ownPreviewPrefix.exec(message) : null;
    const suffix = prefix ? message.slice(prefix[0].length) : '';
    return {
      displayPreview: suffix.trim() ? ui.sentPrefix + suffix : '',
      ownPreview: !unread && ownPreviewPrefix.test(previewKey),
    };
  }

  function isPreviewStatus(preview, title, nativeSlot) {
    if (typingStatus.test(preview) || genericSendStatus.test(preview) || unreadSummaryCount(preview)) return true;
    if (!nativeSlot && (unreadCount.test(preview) || unreadBadge.test(preview))) return true;
    // Group previews may label an individual sender before the status.
    const attributed = /^[^:]+:\s*(.+)$/.exec(preview)?.[1];
    if (attributed && (typingStatus.test(attributed) || genericSendStatus.test(attributed))) return true;

    const name = previewComparison(title);
    if (!name || !preview.toLowerCase().startsWith(name.toLowerCase())) return false;
    const status = /^(?:\s+is\s+|\s*(?:님)?[이가]\s+|\s+)(.+)$/i.exec(preview.slice(name.length))?.[1];
    return !!status && genericSendStatus.test(status);
  }

  // Instagram marks an unread row two ways: a small solid dot, and font-weight 600
  // on the name and preview (read rows are 400). Either one is enough.
  function isUnread(row) {
    for (const element of row.querySelectorAll('span, div')) {
      const rect = element.getBoundingClientRect();
      if (rect.width < 5 || rect.width > 16 || Math.abs(rect.width - rect.height) > 3) continue;
      const background = getComputedStyle(element).backgroundColor;
      if (background && background !== 'transparent' && background !== 'rgba(0, 0, 0, 0)') return true;
    }

    for (const element of row.querySelectorAll('span, div')) {
      const hasText = Array.from(element.childNodes)
        .some((node) => node.nodeType === 3 && node.textContent.trim());
      if (!hasText) continue;
      if (parseInt(getComputedStyle(element).fontWeight, 10) >= 600) return true;
    }
    return false;
  }

  // Instagram shortens a long name with an ellipsis while the row is being drawn and
  // fills in the full one a moment later. The shortened form must never become a name:
  // two group chats that differ only past the cut - "...\ud604\uc815\ud55c\ub2d8 \uc678 4\uba85" and "...\uc678 7\uba85" -
  // would collapse into a single conversation.
  function isTruncated(value) {
    return /[\u2026]\s*$/.test(value) || /\.{3,}\s*$/.test(value);
  }

  function cloneThreadData(row) {
    const entries = threadText(row);
    const lines = entries.filter(({ value }) => value);
    const titleSpan = row.querySelector('span[title]');
    const full = nfc(titleSpan?.getAttribute('title') || '').trim();
    const drawnTitle = lines.find(({ value }) => !isSeparator(value));
    const title = full || drawnTitle?.value || '';
    // An unfinished name must never create a second identity for a recycled row.
    const partial = !full && (!title || isTruncated(title));
    const rest = titleSpan ? lines.filter(({ node }) => !titleSpan.contains(node))
      : lines.slice(lines.indexOf(drawnTitle) + 1);
    // Relative time ticks on its own. Instagram renders it under ABBR[aria-label].
    const times = rest.filter(({ node, value }, i) =>
      node.parentElement?.closest('abbr[aria-label], time')
      || (isTimestamp(value) && !isInstagramPreviewSlot(node) && (
        isSeparator(rest[i - 1]?.value || '')
        || (i > 0 && i === rest.length - 1 && node.parentElement !== rest[i - 1].node.parentElement)
      )));
    const previewParts = rest.filter((entry, i) =>
      !times.includes(entry)
      && !(isSeparator(entry.value) && times.includes(rest[i + 1])));
    const body = previewParts.filter(entry => !isUnreadMetadata(entry, row));

    const message = body.map(({ node }) => node.textContent).join(' ');
    const previewKey = previewComparison(message);
    const unread = isUnread(row);
    const lastPart = body.at(-1);
    const previewSlot = lastPart?.node.parentElement;
    const sourceShape = {
      title,
      nativeSlot: body.length === 1 && isInstagramPreviewSlot(body[0].node),
      separateSender: body.length === 2 && body[0].node.parentElement !== previewSlot ? body[0].value : null,
    };
    const unreadSummary = unreadSummaryCount(previewParts.map(({ value }) => value).join(' '))
      || (!previewKey ? previewParts.find(({ value }) => unreadCount.test(value))?.value : '');
    const statusOnly = !!unreadSummary || isPreviewStatus(previewKey, title, sourceShape.nativeSlot);
    const { displayPreview, ownPreview, caption } = formatThreadPreview(message, previewKey, unread, sourceShape);
    const avatars = Array.from(row.querySelectorAll('img'))
      .map((image) => image.currentSrc || image.src || '')
      .filter(Boolean)
      .slice(0, 4);
    const href = canonicalThreadHref(row);
    const identity = threadIdentity(title, avatars);
    const messageTime = Date.parse(times.at(-1)?.node.parentElement?.closest('time[datetime]')?.getAttribute('datetime') || '');
    if (previewSlot?.childNodes?.length === 1) {
      const prefix = body.slice(0, -1).map(({ node }) => node.textContent).join(' ');
      sourcePreviewSlots.set(previewSlot, { row, identity, href, prefix, preview: lastPart.value, ...sourceShape });
    } else if (!lastPart) {
      // A status can overwrite the same preview element after several messages in one batch.
      // Keep tracking that element for recovery when its status is excluded from the body.
      const status = previewParts.find(({ node }) => {
        const slot = sourcePreviewSlots.get(node.parentElement);
        return slot?.row === row && slot.identity === identity && slot.href === href;
      });
      if (status) {
        const element = status.node.parentElement;
        sourcePreviewSlots.set(element, { ...sourcePreviewSlots.get(element), preview: status.value });
      }
    }
    return {
      key: threadKey(href, identity),
      identity,
      href,
      title,
      preview: message,
      displayPreview,
      caption,
      previewKey,
      messageTime: Number.isFinite(messageTime) ? new Date(messageTime).toISOString() : '',
      ownPreview,
      timestamp: times.at(-1)?.value || '',
      avatarSrcs: avatars,
      searchText: lines.map(({ value }) => value).join(' ').toLocaleLowerCase(),
      unread,
      unreadSummary,
      statusOnly,
      partial,
    };
  }

  const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

  function sourceScroller() {
    const first = sourceThreadRows()[0];
    for (let node = first?.parentElement; node; node = node.parentElement) {
      if (node.scrollHeight > node.clientHeight + 40 && node.clientHeight > 100) return node;
    }
    return null;
  }

  // A Map keeps a key where it was first inserted, so a conversation that just received
  // a message stayed wherever it had been harvested. Rebuilding with it at the front is
  // what actually moves the row to the top.
  function promoteThread(key) {
    const item = threadStore.get(key);
    if (!item) return;
    const rest = Array.from(threadStore.entries()).filter(([entryKey]) => entryKey !== key);
    threadStore.clear();
    threadStore.set(key, item);
    for (const [entryKey, value] of rest) threadStore.set(entryKey, value);
  }

  // Instagram's own list is the authority on order. Whenever it sits at the top, the
  // rows on screen are the newest ones, so they are pulled to the front in exactly that
  // order; a first render against a half-loaded list used to leave the top scrambled.
  function applySourceOrder(keys) {
    const head = keys.filter((key, index) =>
      threadStore.has(key) && keys.indexOf(key) === index);
    if (!head.length || (head.length === 1 && threadStore.keys().next().value === head[0])) return;
    const rest = Array.from(threadStore.entries()).filter(([key]) => !head.includes(key));
    const front = head.map((key) => [key, threadStore.get(key)]);
    threadStore.clear();
    for (const [key, value] of front) threadStore.set(key, value);
    for (const [key, value] of rest) threadStore.set(key, value);
  }

  // Fold URL-less and addressed renderings together only for the same public row.
  // A shared display name alone must never alias two different conversations.
  const identityIndex = new Map();

  function settleKey(item) {
    const known = identityIndex.get(item.identity);
    if (known && known !== item.key) {
      const provisional = item.key.startsWith('name:');
      const knownProvisional = known.startsWith('name:');
      // Two real addresses are two real conversations that happen to share a name.
      if (provisional) return known;
      if (knownProvisional) {
        for (const map of threadCaches) {
          if (!map.has(known)) continue;
          if (!map.has(item.key)) map.set(item.key, map.get(known));
          map.delete(known);
        }
        if (selectedKey === known) selectedKey = item.key;
      }
    }
    return item.key;
  }

  function mergeVisibleRows() {
    if (sourceHeadRestoreTimer) return new Set();
    const scroller = sourceScroller();
    const offset = scroller ? scroller.scrollTop : 0;
    const arrived = [];
    const visible = [];
    const firstPreviewAlerts = new Set();
    let atHead = offset <= 4 && snapshotPrimed && !harvesting && !opening
      && (!notificationsOnly || performance.now() >= notificationBaselineAt);
    const items = sourceThreadRows().map(cloneThreadData).filter(item => !item.partial);
    // Read all explicit addresses first so an ambiguous URL-less copy cannot overwrite another room.
    const addresses = new Map();
    for (const { identity, href } of items) {
      if (!href) continue;
      const previousKey = identityIndex.get(identity);
      const known = addresses.get(identity) || previousKey;
      if (known?.startsWith('https://') && known !== href) {
        if (previousKey?.startsWith('name:')) {
          for (const cache of threadCaches) cache.delete(previousKey);
          if (selectedKey === previousKey) selectedKey = '';
        }
        identityIndex.set(identity, null);
      }
      addresses.set(identity, href);
    }
    for (const item of items) {
      const ambiguous = identityIndex.get(item.identity) === null;
      if (ambiguous) {
        atHead = false;
        if (!item.href) continue;
      }
      item.key = settleKey(item);
      if (!ambiguous) identityIndex.set(item.identity, item.key);
      // Remember how far down the hidden list this conversation was, so opening it
      // later can jump straight there instead of paging from the top.
      if (scroller) sourceOffset.set(item.key, offset);

      const previous = threadStore.get(item.key);
      if (item.statusOnly) {
        // Track the room even while its first preview is pending. A status must never
        // replace the last message or contribute to the notification snapshot.
        if (item.unreadSummary) item.summaryTime = item.messageTime;
        item.preview = '';
        item.displayPreview = '';
        item.caption = undefined;
        item.previewKey = '';
        item.messageTime = '';
        item.ownPreview = false;
      }
      const sourceRead = !!item.previewKey && !item.unread;
      // The virtual list can remount the title before the preview and unread marker.
      if (previous && !item.previewKey) {
        item.preview = previous.preview;
        item.displayPreview = previous.displayPreview;
        item.caption = previous.caption;
        item.previewKey = previous.previewKey;
        item.messageTime = previous.messageTime;
        item.ownPreview = previous.ownPreview;
        item.unread ||= previous.unread;
        item.unreadSummary ||= previous.unreadSummary;
        item.summaryTime ||= previous.summaryTime;
        item.timestamp ||= previous.timestamp;
        item.searchText += ' ' + previewComparison(item.preview).toLocaleLowerCase();
      }
      if (previous?.previewKey === item.previewKey && (!item.messageTime || previous.messageTime > item.messageTime)) {
        item.messageTime = previous.messageTime;
      }

      const read = readOverride.get(item.key);
      if (read) {
        const sourceTime = item.summaryTime || item.messageTime;
        const time = read.pendingTime && sourceTime <= read.pendingTime ? '' : sourceTime;
        // The count of already-read messages can be replaced by their last body.
        const sameOrOlder = item.messageTime && read.messageTime
          ? item.messageTime <= read.messageTime
          : item.timestamp === read.timestamp || relativeThreadAge(item.timestamp) >= relativeThreadAge(read.timestamp);
        const hydrated = read.awaitingSummaryBody && !item.statusOnly && !!item.previewKey && (sourceRead || sameOrOlder);
        if (hydrated) rememberPreview(item);
        if (!sourceRead && (read.previewKey === item.previewKey || hydrated)
            && !(read.messageTime && time > read.messageTime)) {
          item.unread = false;
          if (time && !read.messageTime) read.messageTime = time;
          if (hydrated) {
            read.previewKey = item.previewKey;
            read.awaitingSummaryBody = false;
          }
        } else readOverride.delete(item.key);
      }

      // New unread rooms at the head and known empty rooms can mount the mark before the body.
      const firstPreviewPending = item.unread && ((atHead && !previous)
        || (previous && !previous.previewKey && (!previous.unread || previous.pendingUnreadPreview)));
      item.pendingUnreadPreview = !!(firstPreviewPending && !item.previewKey);
      if (previous) atHead = false;
      if (firstPreviewPending) firstPreviewAlerts.add(item.key);
      threadStore.set(item.key, item);

      // Promote a known room on new activity. An absolute time appearing on the same
      // preview for the first time does not mean a message landed.
      const landed = !!previous
        && ((previous.previewKey && (previous.previewKey !== item.previewKey || hasLaterMessageTime(previous, item)))
          || (!previous.unread && item.unread));
      if (landed) arrived.push(item.key);
      visible.push(item.key);
    }

    // Paging down the list is how the order is collected in the first place, so
    // neither the opening sweep nor a search for one row may reshuffle it on the way.
    if ((harvesting || opening) && offset > 4) return firstPreviewAlerts;
    if (offset <= 4) {
      applySourceOrder(visible);
      return firstPreviewAlerts;
    }
    // Out of sight of the top, a changed conversation still belongs at the front.
    // Source rows run newest first, so promoting in reverse leaves them in that order.
    for (const key of arrived.reverse()) promoteThread(key);
    return firstPreviewAlerts;
  }

  function markOpenedThreadRead(rawHref, rowKey) {
    if (notificationsOnly) return;
    const href = canonicalThreadUrl(rawHref);
    const onInbox = /^\/direct(?:\/inbox)?\/?$/.test(location.pathname);
    if (!href || (!onInbox && canonicalThreadUrl(location.href) !== href)) return;
    const provisional = threadStore.get(rowKey);
    // Some rows have no href. The host can match them only by the exact key
    // it used to open the now visible thread.
    const item = threadStore.get(href)
      ?? (provisional && !provisional.href && identityIndex.get(provisional.identity) === rowKey ? provisional : null);
    if (!item?.unread) return;
    item.unread = false;
    const snapshot = threadSnapshot.get(item.key);
    const awaitingSummaryBody = !!item.unreadSummary;
    const pendingTime = !awaitingSummaryBody && snapshot?.previewKey === item.previewKey ? snapshot.pendingTime : '';
    readOverride.set(item.key, {
      previewKey: item.previewKey,
      messageTime: item.summaryTime || (pendingTime ? '' : item.messageTime),
      timestamp: item.timestamp,
      awaitingSummaryBody,
      pendingTime,
    });
    if (onInbox) renderThreadList();
  }

  // Going back through the SPA keeps the harvested list alive; a real navigation would
  // throw away every conversation collected so far and start the sweep again.
  // The address changes back before Instagram has drawn a single row again. Returning
  // at that moment left the next click searching an empty list.
  async function waitForRows() {
    for (let waited = 0; waited < 5000; waited += 150) {
      if (sourceThreadRows().length) return true;
      await sleep(150);
    }
    return false;
  }

  async function returnToInbox() {
    if (location.pathname.startsWith('/direct/inbox')) return;
    try { history.back(); } catch (_) { }

    for (let waited = 0; waited < 4000; waited += 100) {
      if (location.pathname.startsWith('/direct/inbox')) {
        await waitForRows();
        renderThreadList();
        return;
      }
      await sleep(100);
    }
    post({ type: 'need-inbox' });
  }

  // Setting scrollTop on the derived container does not always move Instagram's
  // virtualised list, which made the search stall out and report "not found" for a
  // conversation that was in the store. Nudging the last rendered row into view
  // advances the list whichever element actually scrolls.
  function pageDown(scroller) {
    const before = scroller.scrollTop;
    const step = Math.max(scroller.clientHeight - 72, 120);
    scroller.scrollTop = Math.min(scroller.scrollTop + step, scroller.scrollHeight);
    if (scroller.scrollTop !== before) return true;

    const rows = sourceThreadRows();
    const last = rows[rows.length - 1];
    if (!last) return false;
    try { last.scrollIntoView({ block: 'end' }); } catch (_) { last.scrollIntoView(false); }
    return true;
  }

  // Instagram virtualises the inbox: only rows inside the viewport exist in the DOM.
  // Page the hidden source list once so the projected list holds every conversation.
  // Projection is injected on NavigationCompleted, well before Instagram has rendered
  // any rows, so the list is waited for rather than treated as a failure.
  async function waitForScroller(attempts = 75) {
    for (let attempt = 0; attempt < attempts; attempt += 1) {
      if (isLoginPage()) return null;
      const scroller = sourceScroller();
      if (scroller) return scroller;
      await sleep(400);
    }
    return null;
  }

  async function harvestThreads() {
    const scroller = await waitForScroller();
    // A genuinely empty inbox is reported by the retry loop's diagnostics instead.
    if (!scroller) return;

    harvesting = true;
    try {
      scroller.scrollTop = 0;
      await sleep(200);

      // Instagram appends older conversations while scrolling, so a stalled scroll
      // usually means "still loading", not "end of list". Give it a few chances.
      let previousTop = -1;
      let stalls = 0;
      for (let page = 0; page < 120; page += 1) {
        if (isLoginPage()) return;
        // Opening a conversation scrolls this same source list; let it finish first.
        while (opening) await sleep(200);

        mergeVisibleRows();
        renderThreadList();

        if (scroller.scrollTop === previousTop) {
          stalls += 1;
          if (stalls >= 4) break;
          await sleep(700);
        } else {
          stalls = 0;
        }

        previousTop = scroller.scrollTop;
        pageDown(scroller);
        await sleep(260);
      }

      scroller.scrollTop = 0;
      await sleep(150);
      mergeVisibleRows();
    } finally {
      harvesting = false;
      snapshotPrimed = false;
      renderThreadList();
    }
  }

  async function findSourceRow(title, exactOnly = false) {
    // `title` may be a single name or a list of candidates.
    // A row's name comes from span[title] only while Instagram truncates it, and from
    // the first text line otherwise, so the same conversation can key two ways
    // depending on scroll position. Match either form.
    const titlesOf = (row) => {
      const attribute = nfc(row.querySelector('span[title]')?.getAttribute('title') || '').trim();
      const lines = textLines(row);
      return [attribute, (lines[0] || '').trim(), cloneThreadData(row).title].filter(Boolean);
    };
    // The friends list and the conversation list rarely spell a person the same way
    // (honorifics, full name vs handle), so every plausible spelling is tried.
    const wanted = (Array.isArray(title) ? title : [title])
      .map((value) => nfc(value).trim())
      .filter((value) => value.length >= 2);
    const hit = (rowTitle) => {
      const left = rowTitle.toLocaleLowerCase();
      return wanted.some((value) => {
        const right = value.toLocaleLowerCase();
        return left === right || (!exactOnly && (left.includes(right) || right.includes(left)));
      });
    };
    const match = () => {
      const rows = sourceThreadRows().filter((row) => titlesOf(row).some(hit));
      return exactOnly && rows.length !== 1 ? null : rows[0];
    };
    let found = match();
    if (found) return found;

    // sourceScroller() is derived from the currently rendered rows, so asking for it
    // mid-scroll can return nothing; wait for the list instead of giving up.
    const scroller = await waitForScroller(exactOnly ? 5 : 75);
    if (!scroller) return null;

    // Jump to the remembered offset first: a conversation far down the list used to
    // cost a full sweep from the top.
    for (const candidate of wanted) {
      if (!sourceOffset.has(candidate)) continue;
      const remembered = sourceOffset.get(candidate);
      for (const guess of [remembered, Math.max(0, remembered - 300), remembered + 300]) {
        scroller.scrollTop = guess;
        await sleep(220);
        found = match();
        if (found) return found;
      }
      break;
    }

    const restore = scroller.scrollTop;
    scroller.scrollTop = 0;
    await sleep(200);

    let previousTop = '';
    let stalls = 0;
    const deadline = exactOnly ? performance.now() + 9000 : Infinity;
    for (let page = 0; page < 160 && performance.now() < deadline; page += 1) {
      found = match();
      if (found) return found;

      const firstKey = (textLines(sourceThreadRows()[0] || document.createElement('div'))[0] || '') + scroller.scrollTop;
      if (firstKey === previousTop) {
        stalls += 1;
        if (stalls >= 5) break;
        await sleep(600);
      } else {
        stalls = 0;
      }

      previousTop = firstKey;
      pageDown(scroller);
      await sleep(260);
    }

    found = match();
    if (found) return found;

    scroller.scrollTop = restore;
    return null;
  }

  function matchesThread(item, key, identity) {
    if (item.partial) return false;
    if (item.href && !key.startsWith('name:')) return item.key === key;
    const known = identityIndex.get(item.identity);
    if (known === null) return false;
    // A queued click can still carry the provisional key after its row has gained an address.
    return item.key === key || known === key || item.identity === identity
      || (item.href && known === item.key && threadKey('', item.identity) === key);
  }

  async function findSourceRowByKey(key, addressOnly = false) {
    const identity = threadStore.get(key)?.identity;
    const match = () => {
      const candidates = sourceThreadRows().map(row => ({ row, item: cloneThreadData(row) }));
      const exact = candidates.find(({ item }) => !item.partial && item.href === key);
      if (exact || addressOnly) return exact?.row || null;
      const rows = candidates.filter(({ item }) => matchesThread(item, key, identity));
      return rows.length === 1 ? rows[0].row : null;
    };
    let found = match();
    if (found) return found;

    const scroller = await waitForScroller(5);
    if (!scroller) return null;
    const restore = scroller.scrollTop;

    // The sweep noted how far down each conversation sat. Jumping there turns an old
    // conversation from a scroll through everything above it into one short hop; the
    // search from the top below is only the fallback when the note is stale.
    if (sourceOffset.has(key)) {
      const remembered = sourceOffset.get(key);
      for (const guess of [remembered, Math.max(0, remembered - 400), remembered + 400]) {
        scroller.scrollTop = guess;
        await sleep(240);
        found = match();
        if (found) return found;
      }
    }

    scroller.scrollTop = 0;
    await sleep(200);

    let previousTop = -1;
    let stalls = 0;
    const deadline = performance.now() + 9000;
    for (let page = 0; page < 160 && performance.now() < deadline; page += 1) {
      found = match();
      if (found) return found;

      if (scroller.scrollTop === previousTop) {
        stalls += 1;
        if (stalls >= 5) break;
        await sleep(600);
      } else {
        stalls = 0;
      }

      previousTop = scroller.scrollTop;
      pageDown(scroller);
      await sleep(260);
    }

    scroller.scrollTop = restore;
    return null;
  }

  function openDiagnostics(wanted) {
    const rows = sourceThreadRows();
    const seen = rows.map((row) => {
      const attribute = nfc(row.querySelector('span[title]')?.getAttribute('title') || '').trim();
      const first = (textLines(row)[0] || '').trim();
      return `${attribute.length}/${first.length}${attribute === first ? '=' : '!'}`;
    });
    return `rows=${rows.length}, store=${threadStore.size}, inStore=${threadStore.has(wanted)}, wantLen=${wanted.length}, seen=${seen.join(',')}`;
  }

  // No thread URL exists until Instagram routes to it, so opening a chat means
  // replaying a real click on the hidden row and waiting for /direct/t/ to appear.
  // The row may be scrolled out of the virtualised list, so it is searched for first.
  async function openThreadByKey(key, title) {
    const wantedKey = String(key || '').trim();
    const wanted = String(title || '').trim();
    if (!wantedKey && !wanted) return;
    // An open that never finished used to leave this latched forever, and every later
    // click on any conversation was dropped in silence.
    if (opening) {
      queuedOpen = { key: wantedKey, title: wanted };
      return;
    }
    opening = true;
    // Finding a conversation can mean paging through Instagram's virtualised list,
    // which takes seconds. Without this the row looked completely unresponsive.
    openingKey = wantedKey || wanted;
    renderThreadList();

    try {
      const row = wantedKey ? await findSourceRowByKey(wantedKey) : await findSourceRow(wanted, true);
      if (!row) {
        reportProjectionError('open', `Conversation not found (${openDiagnostics(wantedKey || wanted)})`);
        return;
      }

      if (!(await openRowElement(row, wanted, wantedKey))) {
        reportProjectionError('open', `Thread route not reached (path=${location.pathname})`);
      }
    } catch (error) {
      reportProjectionError('open', error);
    } finally {
      finishOpening();
    }
  }

  function finishOpening() {
    opening = false;
    openingKey = '';
    const next = queuedOpen;
    queuedOpen = null;
    if (!next && !harvesting) {
      const scroller = sourceScroller();
      if (scroller && scroller.scrollTop > 4) {
        // Monitor the newest virtualized rows again after finding an older room.
        // Ignore stale tail rows until Instagram mounts the head at the new offset.
        clearTimeout(sourceHeadRestoreTimer);
        sourceHeadRestoreTimer = setTimeout(() => {
          sourceHeadRestoreTimer = 0;
          renderThreadList();
        }, 150);
        scroller.scrollTop = 0;
      }
    }
    renderThreadList();
    if (next) setTimeout(() => openThreadByKey(next.key, next.title), 400);
  }

  function ensureStyle() {
    if (document.getElementById(marker)) return;
    const style = document.createElement('style');
    style.id = marker;
    style.textContent = `
      html, body { margin: 0 !important; padding: 0 !important; overflow: hidden !important; background: ${palette.surface} !important; }
      /* Kill every native scrollbar in the document; OnlyDM draws its own. */
      html, body, * { scrollbar-width: none !important; -ms-overflow-style: none !important; }
      ::-webkit-scrollbar { width: 0 !important; height: 0 !important; display: none !important; }
      ::-webkit-scrollbar-thumb, ::-webkit-scrollbar-track { background: transparent !important; }
      body > *:not(#OnlyDmShell).onlydm-source-hidden { visibility: hidden !important; pointer-events: none !important; }
      /* Hidden loaders and indicators still animated every frame: a layout per frame for nothing. */
      body > *:not(#OnlyDmShell).onlydm-source-hidden, body > *:not(#OnlyDmShell).onlydm-source-hidden * { animation-play-state: paused !important; }
      #OnlyDmShell { position: fixed; inset: 0; z-index: 2147483647; display: flex; flex-direction: column; background: ${palette.surface}; color: ${palette.text}; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; overflow: hidden; }
      #OnlyDmShell > .onlydm-scale { width: calc(100% / {{shellScale}}); height: calc(100% / {{shellScale}}); transform: scale({{shellScale}}); transform-origin: top left; display: flex; flex-direction: column; overflow: hidden; }
      #OnlyDmShell * { box-sizing: border-box; }
      #OnlyDmShell .onlydm-thread-list { flex: 1; min-height: 0; overflow-y: auto; overflow-x: hidden; scrollbar-width: none; padding: 6px 8px 12px; }
      #OnlyDmShell .onlydm-thread-list::-webkit-scrollbar, #OnlyDmShell *::-webkit-scrollbar { width: 0 !important; height: 0 !important; display: none !important; }
      /* auto, not thin: specifying scrollbar-width makes Chromium ignore the
         ::-webkit-scrollbar sizing below. */
      #OnlyDmShell .onlydm-thread-list { scrollbar-width: auto !important; }
      #OnlyDmShell .onlydm-thread-list::-webkit-scrollbar { width: 10px !important; display: block !important; }
      #OnlyDmShell .onlydm-thread-list::-webkit-scrollbar-track { background: transparent !important; }
      #OnlyDmShell .onlydm-thread-list::-webkit-scrollbar-thumb { background: ${palette.muted} !important; border-radius: 5px !important; border: 3px solid transparent !important; background-clip: content-box !important; }
      #OnlyDmShell .onlydm-empty { padding: 42px 18px; text-align: center; color: ${palette.muted}; font-size: 13px; }
      #OnlyDmShell .onlydm-thread-row { width: 100%; min-height: 60px; display: grid; grid-template-columns: 42px minmax(0, 1fr) auto; gap: 10px; align-items: center; padding: 8px 10px; border-radius: 9px; cursor: default; user-select: none; }
      /* Rows past the first screenful skip layout and paint until scrolled near. */
      #OnlyDmShell .onlydm-thread-row:nth-child(n+13) { content-visibility: auto; contain-intrinsic-size: auto none auto 60px; }
      #OnlyDmShell .onlydm-thread-row:hover { background: ${palette.surfaceAlt}; }
      #OnlyDmShell .onlydm-thread-row[data-selected="true"] { background: ${palette.surfaceAlt}; }
      #OnlyDmShell .onlydm-thread-row[data-opening="true"] { opacity: .5; }
      #OnlyDmShell .onlydm-avatar { width: 40px; height: 40px; border-radius: 50%; overflow: hidden; background: ${palette.surfaceAlt}; display: grid; place-items: center; color: ${palette.muted}; font-weight: 650; font-size: 15px; gap: 2px; }
      #OnlyDmShell .onlydm-avatar img { width: 100%; height: 100%; object-fit: cover; }
      #OnlyDmShell .onlydm-avatar[data-tiles="2"] { grid-template-columns: 1fr 1fr; }
      #OnlyDmShell .onlydm-avatar[data-tiles="3"] { grid-template-columns: 1fr 1fr; grid-template-rows: 1fr 1fr; }
      #OnlyDmShell .onlydm-avatar[data-tiles="3"] img:first-child { grid-column: span 2; }
      #OnlyDmShell .onlydm-avatar[data-tiles="4"] { grid-template-columns: 1fr 1fr; grid-template-rows: 1fr 1fr; }
      #OnlyDmShell .onlydm-chips { display: flex; gap: 6px; padding: 8px 10px 6px; overflow-x: auto; scrollbar-width: none; flex: 0 0 auto; }
      #OnlyDmShell .onlydm-chips::-webkit-scrollbar { display: none !important; }
      #OnlyDmShell .onlydm-chip { display: inline-flex; align-items: center; gap: 5px; height: 30px; padding: 0 13px; border-radius: 15px; border: 1px solid ${palette.border}; background: ${palette.surface}; color: ${palette.text}; font-family: inherit; font-size: 12px; font-weight: 600; white-space: nowrap; cursor: pointer; user-select: none; }
      #OnlyDmShell .onlydm-chip[aria-pressed="true"] { background: ${palette.accent}; border-color: ${palette.accent}; color: ${palette.accentText}; }
      #OnlyDmShell .onlydm-chip-count { display: inline-flex; align-items: center; justify-content: center; min-width: 17px; height: 17px; padding: 0 5px; border-radius: 9px; background: #FF3B30; color: #FFFFFF; font-size: 10px; font-weight: 700; }
      #OnlyDmShell .onlydm-thread-main { min-width: 0; }
      #OnlyDmShell .onlydm-thread-title { color: ${palette.text}; font-size: 14px; font-weight: 600; line-height: 20px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
      #OnlyDmShell .onlydm-thread-preview { margin-top: 2px; color: ${palette.muted}; font-size: 12px; line-height: 18px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
      #OnlyDmShell .onlydm-thread-time { color: ${palette.muted}; font-size: 10px; white-space: nowrap; }
      #OnlyDmShell .onlydm-thread-side { display: flex; flex-direction: column; align-items: flex-end; gap: 6px; padding-top: 3px; }
      #OnlyDmShell .onlydm-unread-badge { width: 10px; height: 10px; border-radius: 5px; background: #FF3B30; display: none; }
      #OnlyDmShell .onlydm-thread-row[data-unread="true"] .onlydm-unread-badge { display: block; }
      #OnlyDmShell .onlydm-thread-row[data-unread="true"] .onlydm-thread-title { font-weight: 700; }
      #OnlyDmShell .onlydm-thread-row[data-unread="true"] .onlydm-thread-preview { color: ${palette.text}; font-weight: 600; }
    `;
    document.head?.appendChild(style) || document.documentElement.appendChild(style);
  }

  function hideInstagramSurface() {
    if (restoreAuthentication() || !document.body || accountPanelOpen) return;
    for (const child of document.body.children) {
      if (child.id !== shellId) child.classList.add('onlydm-source-hidden');
    }
  }

  function ensureShell() {
    if (!document.body) return null;
    ensureStyle();
    let shell = document.getElementById(shellId);
    if (!shell) {
      shell = document.createElement('section');
      shell.id = shellId;
      shell.setAttribute('aria-label', ui.inboxLabel);
      shell.lang = locale;
      const scaled = document.createElement('div');
      scaled.className = 'onlydm-scale';
      const chips = document.createElement('div');
      chips.className = 'onlydm-chips';
      for (const [mode, label] of [['all', ui.all], ['unread', ui.unread]]) {
        const chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'onlydm-chip';
        chip.dataset.mode = mode;
        const text = document.createElement('span');
        text.textContent = label;
        chip.appendChild(text);
        if (mode === 'unread') {
          const count = document.createElement('span');
          count.className = 'onlydm-chip-count';
          chip.appendChild(count);
        }
        chip.addEventListener('click', () => {
          unreadOnly = mode === 'unread';
          visibleCount = PAGE_SIZE;
          renderThreadList();
        });
        chips.appendChild(chip);
      }
      scaled.appendChild(chips);

      const list = document.createElement('div');
      list.className = 'onlydm-thread-list';
      list.tabIndex = -1;
      // Harvested conversations stay in memory; more are drawn only as the user scrolls.
      list.addEventListener('scroll', () => {
        if (list.scrollTop + list.clientHeight < list.scrollHeight - 240) return;
        const total = matchingThreads().length;
        if (visibleCount >= total) return;
        visibleCount = Math.min(visibleCount + PAGE_SIZE, total);
        renderThreadList();
      });
      const loading = document.createElement('div');
      loading.className = 'onlydm-empty';
      loading.textContent = ui.loading;
      list.appendChild(loading);
      scaled.appendChild(list);
      shell.appendChild(scaled);
      document.body.appendChild(shell);
    }
    hideInstagramSurface();
    return shell;
  }



  function messageKey(previewKey, messageTime, precedingTime) {
    if (messageTime) return JSON.stringify([previewKey, messageTime]);
    return precedingTime ? JSON.stringify([previewKey, '', precedingTime]) : previewKey;
  }

  function hasLaterMessageTime(previous, item) {
    return previous.messageTime && item.messageTime > previous.messageTime;
  }

  function notifyThreadChange(item, allowFirstPreview) {
    const previous = threadSnapshot.get(item.key);
    const samePreview = previous?.previewKey === item.previewKey;
    // The preview can change before Instagram replaces the previous message's timestamp.
    const priorTime = previous?.messageTime || previous?.pendingTime;
    let { messageTime, previewKey } = item;
    let announced = notifiedPreview.get(item.key);
    if (messageTime && messageTime < priorTime && (samePreview || announced?.has(messageKey(previewKey, messageTime)))) return;

    const previousBodyTime = samePreview ? previous.pendingTime : priorTime;
    if (previousBodyTime && messageTime <= previousBodyTime) messageTime = '';
    const pendingTime = messageTime ? '' : previousBodyTime;
    rememberPreview(item, messageTime, pendingTime);

    if (!previewKey || item.ownPreview || (!previous?.previewKey && !allowFirstPreview)) return;
    const key = messageKey(previewKey, messageTime, pendingTime);
    // Attach the late time to the existing alert so a stale remount cannot replay it.
    if (samePreview && !hasLaterMessageTime(previous, { messageTime })) {
      if (messageTime && announced?.delete(messageKey(previewKey, '', previous.pendingTime))) announced.add(key);
      return;
    }
    if (!announced) {
      announced = new Set();
      notifiedPreview.set(item.key, announced);
    }
    if (announced.has(key)) return;
    announced.add(key);
    // Remember the latest preview identities so a stale remount can't replay them.
    while (announced.size > 8) announced.delete(announced.values().next().value);
    post({
      type: 'thread-notification',
      key: item.key,
      href: item.href,
      title: item.title,
      preview: item.preview,
      caption: item.caption,
      messageTime,
      precedingMessageTime: pendingTime || '',
    });
  }

  function rememberPreview(item, messageTime = item.messageTime, pendingTime = '') {
    const snapshot = { previewKey: item.previewKey, messageTime };
    if (pendingTime) snapshot.pendingTime = pendingTime;
    threadSnapshot.set(item.key, snapshot);
  }

  function detectThreadChanges(items, firstPreviewAlerts) {
    if (!items.length) return;
    // Paging the source list surfaces old conversations for the first time; those are
    // history, not new mail, so notifications stay off until the sweep finishes.
    if (harvesting || !snapshotPrimed) {
      for (const item of items) rememberPreview(item);
      snapshotPrimed = !harvesting;
      return;
    }

    for (const item of items) notifyThreadChange(item, firstPreviewAlerts.has(item.key));
  }

  function recoverPreviewChanges(mutations) {
    if (!snapshotPrimed || harvesting || opening || accountPanelOpen || sourceHeadRestoreTimer
      || (notificationsOnly && (!notificationBaselineAt || performance.now() < notificationBaselineAt))) return;

    // A text node can be edited and then detached before the observer callback.
    const removedFrom = new Map();
    for (const { type, target, removedNodes } of mutations) {
      if (type !== 'childList' || !sourcePreviewSlots.has(target)) continue;
      for (const node of removedNodes) {
        if (node.nodeType !== Node.TEXT_NODE) continue;
        const previousParent = removedFrom.get(node);
        removedFrom.set(node, previousParent === undefined || previousParent === target ? target : null);
      }
    }

    const overwritten = [];
    for (const mutation of mutations) {
      const { type, target } = mutation;
      const element = type === 'characterData' ? target.parentElement || removedFrom.get(target) : target;
      if (!sourcePreviewSlots.has(element) || !element.isConnected) continue;
      if (type === 'characterData' && removedFrom.has(target) && removedFrom.get(target) !== element) continue;

      // MutationObserver batches callbacks. The next record's previous text recovers
      // a preview already overwritten by the time the callback runs.
      let preview;
      if (mutation.type === 'characterData') {
        preview = mutation.oldValue;
      } else {
        const [removed] = mutation.removedNodes;
        const [added] = mutation.addedNodes;
        if (mutation.removedNodes.length !== 1 || mutation.addedNodes.length !== 1
          || removed.nodeType !== Node.TEXT_NODE || added.nodeType !== Node.TEXT_NODE) continue;
        preview = removed.data;
      }
      if (preview == null) continue;
      overwritten.push({ element, preview });
    }

    for (const [element, [{ preview: before }, ...previews]] of Map.groupBy(overwritten, change => change.element)) {
      const slot = sourcePreviewSlots.get(element);
      const row = element.closest(sourceRowSelector);
      if (!previews.length || row !== slot.row || slot.preview !== previewComparison(before)) continue;
      const item = cloneThreadData(row);
      const currentSlot = sourcePreviewSlots.get(element);
      // The same element must still hold the preview for the same conversation and sender.
      if (item.partial || slot.identity !== item.identity || slot.href !== item.href
        || currentSlot === slot || currentSlot.prefix !== slot.prefix) continue;
      if (!item.href && !identityIndex.get(item.identity)) continue;
      const key = settleKey(item);
      if (!threadSnapshot.has(key)) continue;

      for (const { preview: text } of previews) {
        const preview = slot.prefix ? slot.prefix + ' ' + text : text;
        const previewKey = previewComparison(preview);
        if (!previewKey || isPreviewStatus(previewKey, item.title, currentSlot.nativeSlot)) continue;
        const { displayPreview, ownPreview, caption } = formatThreadPreview(preview, previewKey, item.unread, currentSlot);
        const incoming = { ...item, key, preview, displayPreview, caption, previewKey, messageTime: '', statusOnly: false, ownPreview };
        const stored = threadStore.get(key);
        notifyThreadChange(incoming, stored?.pendingUnreadPreview === true);
        if (stored) {
          // A trailing typing status restores the most recently observed message.
          threadStore.set(key, { ...stored, preview, displayPreview, caption, previewKey, messageTime: '',
            ownPreview, pendingUnreadPreview: false });
        }
      }
    }
  }

  function createAvatar(item) {
    const avatar = document.createElement('div');
    avatar.className = 'onlydm-avatar';
    const sources = item.avatarSrcs || [];
    if (!sources.length) {
      avatar.textContent = (item.title || '?').trim().slice(0, 1).toUpperCase();
      return avatar;
    }
    avatar.dataset.tiles = String(Math.min(sources.length, 4));
    for (const source of sources) {
      const image = document.createElement('img');
      image.src = source;
      image.alt = '';
      image.draggable = false;
      avatar.appendChild(image);
    }
    return avatar;
  }

  function createThreadRow(item) {
    const row = document.createElement('div');
    row.className = 'onlydm-thread-row';
    row.dataset.key = item.key;
    row.dataset.href = item.href || (item.key.startsWith('https://') ? item.key : '');
    row.dataset.title = item.title;

    row.appendChild(createAvatar(item));

    const main = document.createElement('div');
    main.className = 'onlydm-thread-main';
    const title = document.createElement('div');
    title.className = 'onlydm-thread-title';
    const preview = document.createElement('div');
    preview.className = 'onlydm-thread-preview';
    main.append(title, preview);
    row.appendChild(main);

    const side = document.createElement('div');
    side.className = 'onlydm-thread-side';
    const time = document.createElement('div');
    time.className = 'onlydm-thread-time';
    const badge = document.createElement('div');
    badge.className = 'onlydm-unread-badge';
    side.append(time, badge);
    row.appendChild(side);

    // Bound to the row's key rather than a captured item, because rows are reused.
    row.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      selectedKey = row.dataset.key;
      for (const candidate of document.querySelectorAll('#OnlyDmShell .onlydm-thread-row')) {
        candidate.dataset.selected = String(candidate === row);
      }
    });

    row.addEventListener('dblclick', (event) => {
      event.preventDefault();
      event.stopPropagation();
      // The host may already know this conversation's address, which skips scrolling
      // the hidden list entirely. It asks us back only when it does not.
      post({
        type: 'request-open',
        key: row.dataset.key,
        href: row.dataset.href,
        title: row.dataset.title,
      });
    });

    updateThreadRow(row, item);
    return row;
  }

  // Rows are updated in place. Rebuilding them on every harvest page destroyed the
  // element between mousedown and dblclick, which made conversations unopenable while
  // the list was still loading.
  function updateThreadRow(row, item) {
    row.dataset.key = item.key;
    row.dataset.href = item.href || '';
    row.dataset.title = item.title;

    const unread = String(!!item.unread);
    if (row.dataset.unread !== unread) row.dataset.unread = unread;

    const selected = String(item.key === selectedKey);
    if (row.dataset.selected !== selected) row.dataset.selected = selected;

    const busy = String(item.key === openingKey || item.title === openingKey);
    if (row.dataset.opening !== busy) row.dataset.opening = busy;

    const shownTitle = nicknames[item.key] || item.title;
    const title = row.querySelector('.onlydm-thread-title');
    if (title.textContent !== shownTitle) title.textContent = shownTitle;

    // A count-only row has newer activity whose body is not available yet.
    const previewText = (item.unread && formatUnreadCount(item.unreadSummary))
      || item.displayPreview || item.preview || ui.noPreview;
    const preview = row.querySelector('.onlydm-thread-preview');
    if (preview.textContent !== previewText) preview.textContent = previewText;

    const time = row.querySelector('.onlydm-thread-time');
    const timestamp = formatThreadTime(item.timestamp);
    if (time.textContent !== timestamp) time.textContent = timestamp;

    const sources = (item.avatarSrcs || []).join('|');
    const avatar = row.querySelector('.onlydm-avatar');
    if (avatar.dataset.sources !== sources) {
      const replacement = createAvatar(item);
      replacement.dataset.sources = sources;
      avatar.replaceWith(replacement);
    }
    return row;
  }

  // Search runs over every harvested conversation, not just the drawn page.
  function matchingThreads(items = Array.from(threadStore.values())) {
    if (unreadOnly) items = items.filter((item) => item.unread);
    if (!currentFilter) return items;
    return items.filter((item) => {
      const text = String(item.searchText || '');
      if (text.includes(currentFilter)) return true;
      const nickname = nicknames[item.key];
      if (nickname && nickname.toLocaleLowerCase().includes(currentFilter)) return true;
      // A handle typed in search resolves through the friends roster to that person's
      // display name, which is all the conversation row actually contains.
      return currentAliases.some((alias) => alias && text.includes(alias));
    });
  }

  function filterThreads(query, aliases) {
    const next = nfc(query).trim().toLocaleLowerCase();
    const nextAliases = (aliases || []).map((alias) => nfc(alias).trim().toLocaleLowerCase()).filter(Boolean);
    if (next === currentFilter && nextAliases.join('|') === currentAliases.join('|')) return;
    currentFilter = next;
    currentAliases = nextAliases;
    visibleCount = PAGE_SIZE;
    renderThreadList();
  }
  window.__onlydmFilterThreads = filterThreads;

  function updateChips(unread) {
    for (const chip of document.querySelectorAll('#OnlyDmShell .onlydm-chip')) {
      const active = String((chip.dataset.mode === 'unread') === unreadOnly);
      if (chip.ariaPressed !== active) chip.ariaPressed = active;
      const count = chip.querySelector('.onlydm-chip-count');
      if (!count) continue;
      const text = unread ? String(unread) : '';
      if (count.textContent !== text) count.textContent = text;
      count.style.display = unread ? 'inline-flex' : 'none';
    }
  }

  // Monitor only the newest source rows. Seed slowly mounting rows without alerts.
  let notificationBaselineAt = 0;
  function pollNotifications() {
    if (!isDirectPage() || isLoginPage()) return false;
    const firstPreviewAlerts = mergeVisibleRows();
    const all = Array.from(threadStore.values());
    if (!all.length) return false;
    if (!notificationBaselineAt) {
      notificationBaselineAt = performance.now() + 4000;
      post({ type: 'notification-inbox-seeded' });
    }
    if (performance.now() < notificationBaselineAt) {
      for (const item of all) rememberPreview(item);
      snapshotPrimed = true;
    } else {
      detectThreadChanges(all, firstPreviewAlerts);
    }
    // A long-running account monitor need not retain every room it has ever seen.
    while (threadStore.size > 300) {
      const key = Array.from(threadStore.keys()).at(-1);
      const identity = threadStore.get(key).identity;
      for (const cache of threadCaches) cache.delete(key);
      for (const [alias, mapped] of identityIndex) if (mapped === key) identityIndex.delete(alias);
      if (identityIndex.get(identity) === null && !Array.from(threadStore.values()).some(item => item.identity === identity)) {
        identityIndex.delete(identity);
      }
    }
    return true;
  }

  function renderThreadList() {
    if (restoreAuthentication()) return false;
    authenticationShown = false;
    if (notificationsOnly) return pollNotifications();
    const shell = ensureShell();
    if (!shell) return false;
    if (!reportedOwnProfile) reportOwnProfile();
    const firstPreviewAlerts = mergeVisibleRows();

    const all = Array.from(threadStore.values());
    // Notifications must consider every conversation, even while a search is active.
    detectThreadChanges(all, firstPreviewAlerts);

    const list = shell.querySelector('.onlydm-thread-list');
    if (!list) return false;

    const unread = all.filter((item) => item.unread).length;
    const shown = matchingThreads(all).slice(0, Math.max(visibleCount, PAGE_SIZE));
    const scrollTop = list.scrollTop;

    if (shown.length) {
      const existing = new Map();
      for (const row of list.querySelectorAll('.onlydm-thread-row')) existing.set(row.dataset.key, row);

      const next = shown.map((item) => {
        const row = existing.get(item.key);
        return row ? updateThreadRow(row, item) : createThreadRow(item);
      });

      // Touch the DOM only when the visible set actually changed, so a click in flight
      // is never interrupted by a background harvest page.
      const current = Array.from(list.children);
      const unchanged = current.length === next.length && current.every((node, i) => node === next[i]);
      if (!unchanged) list.replaceChildren(...next);
    } else {
      const empty = document.createElement('div');
      empty.className = 'onlydm-empty';
      empty.textContent = all.length ? ui.noResults : ui.loading;
      list.replaceChildren(empty);
    }

    list.scrollTop = scrollTop;
    updateChips(unread);
    hideInstagramSurface();

    if (all.length !== reportedCounts?.count || unread !== reportedCounts?.unread) {
      reportedCounts = { type: 'inbox-count', count: all.length, unread };
      post(reportedCounts);
    }
    return all.length > 0;
  }

  function attachObserver() {
    if (observer || !document.documentElement) return;
    observer = new MutationObserver((mutations) => {
      const source = mutations.filter((mutation) => {
        const target = mutation.target instanceof Element ? mutation.target : mutation.target.parentElement;
        return !target?.closest?.(`#${shellId}`);
      });
      if (!source.length) return;
      try {
        if (location.pathname.startsWith('/direct/inbox')) {
          recoverPreviewChanges(source);
          if (notificationsOnly) {
            pollNotifications();
            return;
          }
          const firstPreviewAlerts = mergeVisibleRows();
          detectThreadChanges(Array.from(threadStore.values()), firstPreviewAlerts);
        }
      } catch (error) { reportProjectionError('notification', error); }
      clearTimeout(renderTimer);
      renderTimer = setTimeout(() => {
        try { renderThreadList(); } catch (error) { reportProjectionError('render', error); }
      }, 100);
    });
    observer.observe(document.documentElement, { subtree: true, childList: true, characterDataOldValue: true,
      attributeFilter: ['datetime'] });
  }

  function startInboxProjection() {
    try {
      if (notificationsOnly) {
        if (!isDirectPage() || isLoginPage()) return;
        // This page is kept rendering so the list keeps updating, which also drew every
        // loader and indicator animation each frame for a page nobody sees.
        const calm = document.createElement('style');
        calm.textContent = '*, *::before, *::after { animation-play-state: paused !important; }';
        (document.head || document.documentElement).appendChild(calm);
        attachObserver();
        pollNotifications();
        setInterval(() => { try { pollNotifications(); } catch (_) { } }, 3000);
        window.__onlydmInboxRerun = pollNotifications;
        return;
      }
      if (restoreAuthentication()) return;
      if (!isDirectPage()) {
        reportProjectionError('route', `Unexpected path: ${location.pathname}`);
        return;
      }
      ensureShell();
      attachObserver();
      renderThreadList();
      post({ type: 'inbox-ready' });
      // The observer can miss Instagram's own list updates, which left conversations
      // silent after their first notification. A slow poll is the safety net.
      // A new message should show up promptly; five seconds felt like a stall.
      setInterval(() => {
        try { renderThreadList(); } catch (_) { }
      }, 1200);

      window.__onlydmNfc = nfc;
      window.__onlydmState = () => ({
        opening,
        harvesting,
        accountPanelOpen,
        selectedKey,
        storeSize: threadStore.size,
        sourceRows: sourceThreadRows().length,
        hasScroller: !!sourceScroller(),
        path: location.pathname,
      });
      window.__onlydmInboxRerun = () => {
        if (restoreAuthentication()) return;
        renderThreadList();
        reportOwnProfile();
        post({ type: 'inbox-ready' });
        harvestThreads().catch((error) => reportProjectionError('harvest', error));
      };
      harvestThreads().catch((error) => reportProjectionError('harvest', error));
      let retryCount = 0;
      const retry = setInterval(() => {
        try {
          const found = renderThreadList();
          retryCount += 1;
          if (found) {
            clearInterval(retry);
          } else if (retryCount >= 70) {
            clearInterval(retry);
            const d = sourceDiagnostics();
            reportProjectionError('threads', `No DM thread rows detected (rowButtons=${d.rowButtons}, titleSpans=${d.titleSpans}, images=${d.images}, path=${d.path})`);
          }
        } catch (error) {
          clearInterval(retry);
          reportProjectionError('retry', error);
        }
      }, 500);
    } catch (error) {
      reportProjectionError('start', error);
    }
  }

  function moveSelection(delta) {
    const list = document.querySelector('#OnlyDmShell .onlydm-thread-list');
    let rows = Array.from(document.querySelectorAll('#OnlyDmShell .onlydm-thread-row'));
    if (!rows.length) return;

    let index = rows.findIndex((row) => row.dataset.key === selectedKey);
    if (index < 0) index = delta > 0 ? -1 : 0;
    let next = index + delta;

    if (next >= rows.length) {
      // Reveal another page rather than stopping at the bottom of what is drawn.
      const total = matchingThreads().length;
      if (visibleCount < total) {
        visibleCount = Math.min(visibleCount + PAGE_SIZE, total);
        renderThreadList();
        rows = Array.from(document.querySelectorAll('#OnlyDmShell .onlydm-thread-row'));
      }
    }

    next = Math.max(0, Math.min(next, rows.length - 1));
    selectedKey = rows[next].dataset.key;
    renderThreadList();

    const current = list?.querySelector('.onlydm-thread-row[data-selected="true"]');
    if (current) current.scrollIntoView({ block: 'nearest' });
  }

  // The friends list needs the signed-in account's own profile path, which is the
  // only profile link Instagram puts in its navigation.
  function reportOwnProfile() {
    const skip = new Set(['/', '/explore/', '/reels/', '/direct/inbox/']);
    for (const anchor of document.querySelectorAll('a[href^="/"]')) {
      const href = anchor.getAttribute('href') || '';
      if (skip.has(href)) continue;
      if (!/^[/][A-Za-z0-9._]{1,30}[/]$/.test(href)) continue;
      reportedOwnProfile = true;
      post({ type: 'own-profile', username: href.slice(1, -1) });
      return;
    }
  }

  // Someone you have never messaged has no row to click, so the conversation is
  // created through Instagram's own "new message" dialog. Nothing is sent: this only
  // opens the room.
  async function startNewChat(handle, title) {
    const wanted = String(handle || '').trim();
    if (!wanted) return false;

    const icon = document.querySelector('svg[aria-label="새로운 메시지"], svg[aria-label="New message"]');
    const button = icon && icon.closest('[role="button"], button');
    if (!button) { reportProjectionError('new-chat', 'new message button not found'); return false; }
    button.click();

    const input = await waitForRecipientInput();
    if (!input) { reportProjectionError('new-chat', 'recipient search not found'); return false; }
    setNativeValue(input, wanted);

    let picked = null;
    for (let waited = 0; waited < 8000 && !picked; waited += 300) {
      await sleep(300);
      const exact = recipientRows().filter(image => recipientScore(image, normaliseHandle(wanted)) === 3);
      picked = exact.length === 1 ? exact[0] : null;
    }
    if (!picked) { reportProjectionError('new-chat', `no match for ${wanted}`); return false; }
    picked.click();
    await sleep(600);

    const confirm = await waitForRecipientConfirm();
    if (!confirm) { reportProjectionError('new-chat', 'chat button not usable'); return false; }
    if (await activateThread(() => confirm.click(), '', title || wanted, 8000) === true) return true;
    reportProjectionError('new-chat', 'thread route not reached');
    return false;
  }

  // Full page navigations are stopped by the inbox host. Only the click currently
  // waiting for a thread may consume the validated route it sends back.
  async function activateThread(action, key, title, timeout) {
    const bridge = window.chrome?.webview;
    const expectedHref = canonicalThreadUrl(key);
    const expectedPath = expectedHref && new URL(expectedHref).pathname;
    let routedHref = '';
    const receive = (event) => {
      if (event.data?.type === 'thread-route' && !routedHref) routedHref = event.data.href || '';
    };
    bridge?.addEventListener('message', receive);
    try {
      action();
      for (let waited = 0; waited < timeout; waited += 100) {
        const spa = location.pathname.startsWith('/direct/t/');
        const href = spa ? location.href : routedHref;
        if (href) {
          const actualHref = canonicalThreadUrl(href);
          if (expectedPath && (!actualHref || new URL(actualHref).pathname !== expectedPath)) {
            if (spa) await returnToInbox();
            return 'mismatch';
          }
          post({ type: 'open-thread', href, key, title });
          if (spa) await returnToInbox();
          return true;
        }
        await sleep(100);
      }
      return false;
    } finally {
      bridge?.removeEventListener('message', receive);
    }
  }

  // A bare .click() is ignored often enough to matter: the row may have been scrolled
  // out of view, or Instagram may want the whole pointer sequence a mouse would send.
  function clickRow(element, matches) {
    try { element.scrollIntoView({ block: 'center' }); } catch (_) { }
    if (!document.contains(element) || !matches(element)) return;
    const rect = element.getBoundingClientRect();
    const x = Math.round(rect.left + rect.width / 2);
    const y = Math.round(rect.top + rect.height / 2);
    const options = { bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0 };
    for (const type of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click']) {
      const Kind = type.startsWith('pointer') && window.PointerEvent ? PointerEvent : MouseEvent;
      element.dispatchEvent(new Kind(type, options));
    }
  }

  async function openRowElement(row, title, requestedKey = '') {
    const item = requestedKey ? threadStore.get(requestedKey) : cloneThreadData(row);
    const key = requestedKey || settleKey(item);
    const matches = (candidate) => matchesThread(cloneThreadData(candidate), key, item?.identity);

    // Recheck the requested key after lookup: the mounted element can now be a different room.
    for (let attempt = 0; attempt < 3; attempt += 1) {
      let target = row && document.contains(row) && matches(row) ? row : null;
      if (!target) {
        const candidates = sourceThreadRows().filter(matches);
        target = candidates.length === 1 ? candidates[0] : null;
      }
      if (!target) return false;

      const href = canonicalThreadHref(target);
      if (href) {
        post({ type: 'open-thread', href, key, title });
        return true;
      }
      const result = await activateThread(() => clickRow(target, matches), key, title, 2500);
      if (result === true) return true;
      row = result === 'mismatch' ? await findSourceRowByKey(key, true) : null;
      if (result === 'mismatch' && !row) return false;
    }
    return false;
  }

  function inboxSearchInput() {
    return Array.from(document.querySelectorAll('input'))
      .find((input) => !input.closest(`#${shellId}`)) || null;
  }

  function setNativeValue(input, value) {
    const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')?.set;
    input.focus();
    if (setter) setter.call(input, value);
    else if (input.isContentEditable) input.textContent = value;
    else input.value = value;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }

  // The friends list and the conversation list spell people differently, so matching
  // by name is unreliable. Instagram's own DM search resolves a handle to the right
  // conversation - including people never messaged before.
  async function openFriendViaSearch(handle, title) {
    const wanted = String(handle || '').trim();
    if (!wanted) return false;

    const input = inboxSearchInput();
    if (!input) return false;

    setNativeValue(input, wanted);

    // Search returns group conversations that merely contain this person too, and a
    // group's text carries the handle as well. Only one-to-one rows qualify, and an
    // exact handle line beats a partial one.
    const needle = wanted.toLowerCase();
    let picked = null;
    for (let waited = 0; waited < 8000 && !picked; waited += 300) {
      await sleep(300);

      const candidates = sourceThreadRows()
        .map((row) => {
          const lines = textLines(row).map((line) => line.toLowerCase());
          return {
            row,
            avatars: row.querySelectorAll('img').length,
            exact: lines.some((line) => line === needle),
            contains: lines.some((line) => line.includes(needle)),
          };
        })
        .filter((candidate) => candidate.contains && candidate.avatars <= 1);

      const exact = candidates.filter(candidate => candidate.exact);
      picked = exact.length === 1 ? exact[0].row : null;
    }
    if (!picked) {
      setNativeValue(input, '');
      return false;
    }

    const opened = await openRowElement(picked, title || wanted);
    setNativeValue(inboxSearchInput() || input, '');
    return opened;
  }

  function recipientInput() {
    return document.querySelector('div[role="dialog"]')?.querySelector('input, textarea, [contenteditable="true"]');
  }

  async function waitForRecipientInput() {
    for (let waited = 0; waited < 8000; waited += 200) {
      const input = recipientInput();
      if (input) return input;
      await sleep(200);
    }
    return null;
  }

  async function waitForRecipientConfirm() {
    for (let waited = 0; waited < 5000; waited += 200) {
      const dialog = document.querySelector('div[role="dialog"]');
      const button = Array.from(dialog?.querySelectorAll('[role="button"], button') || [])
        .find((element) => /^(채팅|다음|chat|next)$/i.test((element.textContent || '').trim())
          && !element.disabled && element.getAttribute('aria-disabled') !== 'true');
      if (button) return button;
      await sleep(200);
    }
    return null;
  }

  function recipientRows() {
    const dialog = document.querySelector('div[role="dialog"]');
    if (!dialog) return [];
    return Array.from(dialog.querySelectorAll('img[alt="사용자 아바타"], img[alt*="아바타"], img[alt="User avatar"], img[alt*="avatar" i]'));
  }

  // Search results may ignore punctuation; recipient identity must preserve it.
  function normaliseHandle(value) {
    return String(value || '').trim().replace(/^@/, '').toLowerCase();
  }

  function recipientScore(image, needle) {
    const option = image.closest?.('[role="option"]');
    let node = image;
    for (let i = 0; i < 8 && node.parentElement; i += 1) {
      node = node.parentElement;
      if (node.querySelectorAll('img').length !== 1 || (node.textContent || '').length > 400) break;
      const links = Array.from(node.querySelectorAll('a[href]')).map(link => {
        try {
          const url = new URL(link.getAttribute('href'), location.origin);
          return url.origin === location.origin && /^\/[A-Za-z0-9._]{1,30}\/?$/.test(url.pathname)
            ? normaliseHandle(url.pathname.replace(/\//g, '')) : '';
        } catch (_) { return ''; }
      }).filter(Boolean);
      if (links.length) return new Set(links).size === 1 && links[0] === needle ? 3 : 0;
      if (option) {
        if (node !== option) continue;
        // The official result presents display name first and the username second.
        const fields = Array.from(option.querySelectorAll('span[dir]'));
        return fields.length === 2 && normaliseHandle(fields[1].textContent) === needle ? 3 : 0;
      }
      const handles = new Set(textLines(node).map(normaliseHandle).filter(value => /^[a-z0-9._]{1,30}$/.test(value)));
      if (handles.size) return handles.size === 1 && handles.has(needle) ? 3 : 0;
    }
    return 0;
  }

  // Instagram decides one-to-one vs group from how many recipients are ticked, and it
  // reuses an existing room when one already matches, so OnlyDM just picks people.
  async function startRoom(handles) {
    const wanted = (handles || []).map((handle) => String(handle || '').trim()).filter(Boolean);
    if (!wanted.length || opening) return;

    opening = true;
    openingKey = wanted[0];
    renderThreadList();

    try {
      const icon = document.querySelector('svg[aria-label="새로운 메시지"], svg[aria-label="New message"]');
      const button = icon && icon.closest('[role="button"], button');
      if (!button) { reportProjectionError('new-room', 'new message button not found'); return; }
      button.click();

      for (const handle of wanted) {
        // Selecting a recipient can replace the search input along with the dialog.
        const input = await waitForRecipientInput();
        if (!input) { reportProjectionError('new-room', 'recipient search not found'); return; }
        setNativeValue(input, handle);

        const needle = normaliseHandle(handle);
        let picked = null;
        for (let waited = 0; waited < 8000 && !picked; waited += 150) {
          await sleep(150);

          const exact = recipientRows().filter(image => recipientScore(image, needle) === 3);
          picked = exact.length === 1 ? exact[0] : null;
        }
        if (!picked) { reportProjectionError('new-room', `no match for ${handle}`); return; }

        // Each extra person used to cost more than a second of fixed waiting, which
        // made group creation drag; the waits now only cover the actual redraw.
        picked.click();
        await sleep(250);

        const currentInput = recipientInput();
        if (currentInput) setNativeValue(currentInput, '');
        await sleep(200);
      }

      const confirm = await waitForRecipientConfirm();

      if (!confirm) {
        const live = document.querySelector('div[role="dialog"]');
        const labels = live
          ? Array.from(live.querySelectorAll('[role="button"], button'))
              .map((element) => (element.textContent || '').trim())
              .filter(Boolean).slice(0, 6).join('|')
          : 'no-dialog';
        reportProjectionError('new-room', `chat button not usable (saw: ${labels})`);
        return;
      }

      if (await activateThread(() => confirm.click(), '', wanted.join(', '), 10000) === true) return;
      reportProjectionError('new-room', 'thread route not reached');
    } catch (error) {
      reportProjectionError('new-room', error);
    } finally {
      finishOpening();
    }
  }

  async function openFriend(name, handle) {
    if (opening) return;

    const label = nfc(name).trim();
    opening = true;
    openingKey = label;
    renderThreadList();
    try {
      if (await openFriendViaSearch(handle, label)) return;

      await startNewChat(handle, name);
    } catch (error) {
      reportProjectionError('new-chat', error);
    } finally {
      finishOpening();
    }
  }

  function openSelectedThread() {
    const row = document.querySelector(
      `#OnlyDmShell .onlydm-thread-row[data-key="${selectedKey}"]`
    ) || document.querySelector('#OnlyDmShell .onlydm-thread-row');
    if (!row) return;
    post({
      type: 'request-open',
      key: row.dataset.key,
      href: row.dataset.href,
      title: row.dataset.title,
    });
  }

  // Keyboard has to be handled in the page: while the WebView holds focus, WPF never
  // sees the key at all.
  document.addEventListener('keydown', (event) => {
    if (event.defaultPrevented || event.isComposing || isLoginPage() || accountPanelOpening || accountPanelOpen) return;
    if (event.key === 'Escape') {
      post({ type: 'close-window' });
      return;
    }
    const active = document.activeElement;
    const typing = !!active
      && (active.tagName === 'INPUT' || active.tagName === 'TEXTAREA' || active.isContentEditable);
    // Instagram's account panel leaves focus on one of its own inputs. That field is
    // inside the hidden surface, so it must not disable keys for the visible list.
    if (typing && !active.closest('.onlydm-source-hidden')) return;

    const filterHasFocus = active?.closest('#OnlyDmShell .onlydm-chip');
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      if (filterHasFocus) document.querySelector('#OnlyDmShell .onlydm-thread-list')?.focus({ preventScroll: true });
      moveSelection(event.key === 'ArrowDown' ? 1 : -1);
      return;
    }

    if (event.key !== 'Enter' || filterHasFocus) return;
    event.preventDefault();
    openSelectedThread();
  }, true);

  let accountPanelOpening = false;
  let accountOverlayObserver = null;
  const accountHidden = new Set();

  function isolateAccountDialog() {
    const dialogs = Array.from(document.querySelectorAll('div[role="dialog"]'));
    const dialog = dialogs.find((node) => !node.querySelector('div[role="dialog"]'));
    for (const element of accountHidden) element.classList.remove('onlydm-account-hidden');
    accountHidden.clear();
    if (!dialog) return;
    for (let node = dialog; node?.parentElement; node = node.parentElement) {
      node.classList.remove('onlydm-source-hidden');
      for (const sibling of node.parentElement.children) {
        if (sibling === node) continue;
        sibling.classList.add('onlydm-account-hidden');
        accountHidden.add(sibling);
      }
      if (node.parentElement === document.body) break;
    }
  }

  function showInstagramSurface() {
    accountPanelOpen = true;
    let style = document.getElementById('onlydm-account-style');
    if (!style) {
      style = document.createElement('style');
      style.id = 'onlydm-account-style';
      style.textContent = '.onlydm-account-hidden { visibility: hidden !important; pointer-events: none !important; }'
        + ' .onlydm-account-hidden, .onlydm-account-hidden * { animation-play-state: paused !important; }';
      document.head.appendChild(style);
    }
    isolateAccountDialog();
    const shell = document.getElementById(shellId);
    if (shell) shell.style.setProperty('display', 'none', 'important');
    accountOverlayObserver = new MutationObserver(isolateAccountDialog);
    accountOverlayObserver.observe(document.body, { subtree: true, childList: true });
  }

  function restoreProjection() {
    if (restoreAuthentication()) return;
    accountPanelOpen = false;
    accountPanelOpening = false;
    accountOverlayObserver?.disconnect();
    accountOverlayObserver = null;
    for (const element of accountHidden) element.classList.remove('onlydm-account-hidden');
    accountHidden.clear();
    try { document.activeElement?.blur?.(); } catch (_) { }
    const shell = document.getElementById(shellId);
    if (shell) shell.style.removeProperty('display');
    hideInstagramSurface();
    renderThreadList();
    post({ type: 'account-panel-closed' });
  }

  // The real Instagram chooser may require a separate sign-in for a linked profile.
  // Only that chooser is revealed; credentials stay in Instagram's own form.
  async function openAccountPanel() {
    if (notificationsOnly || accountPanelOpening || accountPanelOpen) return;
    const trigger = Array.from(document.querySelectorAll('div[role="button"]'))
      .find((element) => element.querySelector('svg[aria-label="아래쪽 V자형 아이콘"], svg[aria-label="Down chevron icon"]'));
    if (!trigger) {
      reportProjectionError('account', 'Account switcher not found');
      return;
    }

    accountPanelOpening = true;
    try {
      trigger.click();
      for (let waited = 0; waited < 4000 && !document.querySelector('div[role="dialog"]'); waited += 100) {
        await sleep(100);
      }
      if (!document.querySelector('div[role="dialog"]')) {
        reportProjectionError('account', 'Account chooser did not open');
        return;
      }
      showInstagramSurface();
      post({ type: 'account-panel-opened' });
      while (document.querySelector('div[role="dialog"]')) await sleep(200);
    } finally {
      restoreProjection();
    }
  }

  function applyPalette(next) {
    if (restoreAuthentication() || !next) return;
    Object.assign(palette, next);
    document.getElementById(marker)?.remove();
    ensureStyle();
    renderThreadList();
  }

  window.chrome?.webview?.addEventListener('message', (event) => {
    if (event.data?.type === 'nicknames') {
      nicknames = event.data.map || {};
      renderThreadList();
    }
    if (event.data?.type === 'filter-threads') filterThreads(event.data.query || '', event.data.aliases);
    if (event.data?.type === 'open-row') {
      openThreadByKey(event.data.key || '', event.data.title || '');
    }
    if (event.data?.type === 'mark-thread-read') markOpenedThreadRead(event.data.href, event.data.key);
    if (event.data?.type === 'open-friend') openFriend(event.data.name, event.data.handle);
    if (event.data?.type === 'new-room') startRoom(event.data.handles);
    if (event.data?.type === 'set-theme') applyPalette(event.data.palette);
    if (event.data?.type === 'open-selected') openSelectedThread();
    if (event.data?.type === 'open-account-panel') openAccountPanel();
    if (event.data?.type === 'move-selection') moveSelection(event.data.delta > 0 ? 1 : -1);
  });

  window.__onlydmInboxRerun = startInboxProjection;
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', startInboxProjection, { once: true });
  } else {
    startInboxProjection();
  }
})();
""";
    }

    public static string BuildChatScript(AppThemePalette palette, bool forwardExternalLinks = false, AppLanguage language = AppLanguage.Auto)
    {
        var paletteJson = JsonSerializer.Serialize(ChatPalette(palette));
        var languageJson = JsonSerializer.Serialize(AppLanguageChoice.InstagramCode(language));

        return $$"""
(() => {
  const palette = {{paletteJson}};
  let chatLanguage = typeof __onlydmChatLanguage === 'string' ? __onlydmChatLanguage : {{languageJson}};
  const marker = 'onlydm-chat-style';
  // Linux passes saved colors into the isolated world before the conversation is shown.
  const customColors = typeof __onlydmChatColors !== 'undefined' && __onlydmChatColors;
  if (customColors && [customColors.background, customColors.incoming, customColors.outgoing]
      .every(value => typeof value === 'string' && /^#[0-9a-f]{6}$/i.test(value))) {
    const textOn = (hex) => {
      const linear = (byte) => {
        const value = parseInt(byte, 16) / 255;
        return value <= .04045 ? value / 12.92 : ((value + .055) / 1.055) ** 2.4;
      };
      const luminance = .2126 * linear(hex.slice(1, 3)) + .7152 * linear(hex.slice(3, 5)) + .0722 * linear(hex.slice(5, 7));
      return (luminance + .05) / .05 >= 1.05 / (luminance + .05) ? '#000000' : '#FFFFFF';
    };
    const text = textOn(customColors.background);
    Object.assign(palette, {
      background: customColors.background, text, dark: text === '#FFFFFF',
      incoming: customColors.incoming, incomingText: textOn(customColors.incoming),
      outgoing: customColors.outgoing, outgoingText: textOn(customColors.outgoing),
      border: text === '#FFFFFF' ? '#4B515C' : '#DEE3EA',
    });
  }
  const modalSelector = '[role="dialog"][aria-modal="true"]';
  const modalPortalSelector = 'body.onlydm-solo > .onlydm-branch:not(.onlydm-chat-fill)';
  const videoPlayerSelector = '[data-onlydm-video-player]';
  const videoCloseSelector = '[data-onlydm-video-close]';
  const infoLabels = '[aria-label="대화 정보"], [aria-label="Conversation information" i], [aria-label="Chat details" i]';
  const chatButtons = 'button, [role="button"]';
  const videoPath = `:is(${videoPlayerSelector}, ${videoCloseSelector}, :has(${videoPlayerSelector}, ${videoCloseSelector}))`;
  const sendLabels = '[aria-label="보내기"], [aria-label="메시지 보내기"], [aria-label="Send" i], [aria-label="Send message" i]';
  const sendIcon = `[data-onlydm-chat] :is(svg:is(${sendLabels}), :is(button, [role="button"]):is(${sendLabels}) svg):not([data-pagelet="IGDMessagesList"] *)`;
  const composerIcons = [
    ['[aria-label="이모티콘 선택"], [aria-label*="emoji" i]',
      '<circle cx="12" cy="12" r="9"/><path d="M8.5 14a4 4 0 0 0 7 0M9 9.5h.01m6 0h.01"/>'],
    ['[aria-label="음성 클립"], [aria-label="Voice clip" i], [aria-label="Voice message" i]',
      '<rect x="9" y="3" width="6" height="12" rx="3"/><path d="M5.5 11v1a6.5 6.5 0 0 0 13 0v-1M12 18.5V22m-3 0h6"/>'],
    ['[aria-label="사진 또는 동영상 추가"], [aria-label*="photo or video" i]',
      '<rect x="3" y="3" width="18" height="18" rx="3"/><circle cx="8.5" cy="8.5" r="1.5"/><path d="m21 15-4.5-4.5L6 21"/>'],
  ].map(([labels, drawing]) => {
    const icon = encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="black" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round">${drawing}</svg>`);
    return `.onlydm-compose-pill svg:is(${labels}) {
      width: 22px; height: 22px; background: currentColor;
      mask: url("data:image/svg+xml,${icon}") center / contain no-repeat;
    }`;
  }).join('\n');
  let observer = null;
  let timer = 0;
  let readyPosted = false;
  let infoOpen = false;
  let lastControls = '';
  // Leaving and deleting are the only actions OnlyDM does not provide itself. Renaming
  // is deliberately not among them: Instagram's rename changes the name for everyone in
  // the conversation, while OnlyDM's stays on this machine.
  const detailsKeep = /나가기|삭제|leave|delete/i;

  // Names the user chose. The page draws them in its own header and in the member list,
  // so both are rewritten in place rather than left showing Instagram's version.
  let localNames = { title: '', shown: '', people: {} };
  const originalText = new WeakMap();
  let lastRename = 0;
  let detailsAnchor = null;
  let detailsPanel = null;
  let lastConversation = null;
  let videoViewer = null;
  let lastHistoryClick = -Infinity;
  const bubbleLayout = new ResizeObserver(() => {
    const chat = lastConversation;
    if (chat?.classList.contains('onlydm-bubbles-pending') && styleBubbles(chat)) {
      chat.classList.remove('onlydm-bubbles-pending');
      localizeUnreadDividers(messageList());
    }
  });

  function post(message) {
    try { window.chrome?.webview?.postMessage(message); } catch (_) { }
  }

  function reportProjectionError(stage, error) {
    const message = String(error?.message || error || 'Unknown projection error');
    post({ type: 'projection-error', stage, message });
  }

  function ensureStyle() {
    if (document.getElementById(marker)) return;
    const style = document.createElement('style');
    style.id = marker;
    style.textContent = `
      html, body {
        margin: 0 !important; padding: 0 !important; background: ${palette.background} !important;
        color: ${palette.text} !important; overflow: hidden !important;
        color-scheme: ${palette.dark ? 'dark' : 'light'};
        --ig-primary-background: ${palette.background};
        --ig-secondary-background: ${palette.surface};
        --ig-highlight-background: ${palette.surfaceAlt};
        --ig-primary-text: ${palette.text};
        --ig-secondary-text: ${palette.muted};
        --ig-separator: ${palette.border};
      }
      * { scrollbar-width: none !important; }
      *::-webkit-scrollbar { width: 0 !important; height: 0 !important; display: none !important; }
      [data-onlydm-chat] { background: ${palette.background} !important; color: ${palette.text} !important; }
      [data-onlydm-chat] button, [data-onlydm-chat] input, [data-onlydm-chat] textarea,
      [data-onlydm-chat] [contenteditable="true"] { color: ${palette.text} !important; }
      [data-onlydm-chat] svg { color: ${palette.text} !important; }
      [data-onlydm-chat] :is(button:not(:disabled), [role="button"]:not([aria-disabled="true"]), a[href]) { cursor: pointer; }
      [data-onlydm-chat] { height: 100dvh !important; min-height: 0 !important; max-height: none !important; padding-bottom: 0 !important; box-sizing: border-box; }
      [data-onlydm-chat-header] { display: none !important; }
      .onlydm-chat-fill { height: 100% !important; min-height: 0 !important; max-height: none !important; padding-bottom: 0 !important; margin-bottom: 0 !important; box-sizing: border-box; }
      .onlydm-chat-stack { display: flex !important; flex-direction: column !important; }
      .onlydm-chat-history { flex: 1 1 0 !important; min-height: 0 !important; }
      .onlydm-bubbles-pending .onlydm-chat-history { visibility: hidden !important; }
      .onlydm-chat-composer { flex: 0 0 auto !important; order: 1; margin-bottom: 0 !important; padding-bottom: 0 !important; }
      .onlydm-compose-pill { background: ${palette.dark ? '#343941' : palette.surface} !important; color: ${palette.dark ? '#F2F4F8' : '#171A21'} !important; border: 0 !important; border-radius: 24px !important; box-shadow: inset 0 0 0 1px ${palette.border} !important; min-height: 46px !important; }
      .onlydm-compose-pill :is(button, input, textarea, [contenteditable="true"], svg) { color: inherit !important; }
      .onlydm-compose-pill :is(button, [role="button"]):has(svg:is([aria-label*="스티커"], [aria-label*="sticker" i])) { display: none !important; }
      ${composerIcons}
      /* The send control is mounted as the user types. Color it before the observer runs. */
      ${sendIcon} { --onlydm-send-color: ${palette.dark ? '#000000' : '#FFFFFF'}; color: var(--onlydm-send-color) !important; }
      ${sendIcon}:not([fill="none"]), ${sendIcon} [fill]:not([fill="none"]) { fill: var(--onlydm-send-color) !important; }
      ${sendIcon}[stroke]:not([stroke="none"]), ${sendIcon} [stroke]:not([stroke="none"]) { stroke: var(--onlydm-send-color) !important; }
      textarea, [contenteditable="true"] { caret-color: currentColor !important; }
      input, textarea { border-color: ${palette.border} !important; }
      /* Portal dialogs otherwise sit below the viewport-height conversation in body. */
      ${modalPortalSelector}:has(${modalSelector}) {
        position: fixed !important; inset: 0 !important;
      }
      [data-onlydm-video-viewer] {
        position: fixed !important; inset: 0 !important; width: 100dvw !important; height: 100dvh !important;
        max-width: none !important; max-height: none !important; margin: 0 !important; padding: 0 !important;
        transform: none !important; overflow: hidden !important; background: #111317 !important;
        pointer-events: auto !important; z-index: 2147483647 !important;
      }
      [data-onlydm-video-viewer] > :not(${videoPath}),
      [data-onlydm-video-viewer] :has(${videoPlayerSelector}, ${videoCloseSelector}) > :not(${videoPath}) {
        display: none !important;
      }
      [data-onlydm-video-viewer] :has(${videoPlayerSelector}, ${videoCloseSelector}) {
        position: static !important; transform: none !important; translate: none !important;
        contain: none !important; overflow: visible !important;
      }
      [data-onlydm-video-viewer] ${videoPlayerSelector} {
        position: fixed !important; inset: 50% auto auto 50% !important;
        transform: translate(-50%, -50%) !important; margin: 0 !important;
        width: auto !important; height: auto !important; min-width: 0 !important; min-height: 0 !important;
        max-width: min(420px, calc(100dvw - 32px)) !important;
        max-height: min(680px, calc(100dvh - 88px)) !important;
        aspect-ratio: auto 9 / 16; object-fit: contain !important; background: #000;
        border-radius: 10px; pointer-events: auto !important; z-index: 1;
      }
      [data-onlydm-video-viewer] ${videoCloseSelector} {
        position: fixed !important; inset: 12px 12px auto auto !important;
        transform: none !important; color: #fff !important;
        pointer-events: auto !important; z-index: 2 !important;
      }
      /* Anything Instagram mounts beside the conversation is hidden the moment it is
         inserted. Waiting for the observer to hide it let the panel flash in first. */
      .onlydm-solo > :not(.onlydm-branch) { display: none !important; }
    `;
    document.head?.appendChild(style) || document.documentElement.appendChild(style);
  }

  function inputElement() {
    const list = messageList();
    for (let branch = list?.parentElement; branch && branch !== document.body; branch = branch.parentElement) {
      const editor = Array.from(branch.querySelectorAll('textarea, [contenteditable="true"]')).find(node =>
        !list.contains(node) && !node.closest('dialog, [role="dialog"], [role="alertdialog"], [hidden]')
        && !!(list.compareDocumentPosition(node) & Node.DOCUMENT_POSITION_FOLLOWING));
      if (editor) return editor;
    }
    return null;
  }

  function messageList() {
    return document.querySelector('[data-pagelet="IGDMessagesList"]');
  }

  function chatHeaderButton(labels) {
    const list = messageList();
    for (let branch = list?.parentElement; branch && branch !== document.body; branch = branch.parentElement) {
      const matches = new Set(Array.from(branch.querySelectorAll(labels), node => node.closest(chatButtons))
        .filter(button => button && !!(button.compareDocumentPosition(list) & Node.DOCUMENT_POSITION_FOLLOWING)
          && !button.matches(':disabled') && !button.closest('[aria-disabled="true"], dialog, [role="dialog"], [hidden]')));
      if (matches.size) return matches.size === 1 ? matches.values().next().value : null;
    }
    return null;
  }

  const unreadDividerText = /^(?:New messages|새 메시지)$/i;
  const unreadDividerCopy = [[unreadDividerText, '새 메시지', 'New messages']];
  const composerPlaceholder = /^(?:Message|메시지 입력)(?:\s*(?:\.{3}|…))?$/i;
  const composerText = [
    [/^(?:Emoji|Choose an emoji|이모티콘 선택)$/i, '이모티콘 선택', 'Choose an emoji'],
    [/^(?:Voice clip|Voice message|음성 클립|음성 메시지)$/i, '음성 클립', 'Voice clip'],
    [/^(?:Add (?:a )?photo or video|사진 또는 동영상 추가)$/i, '사진 또는 동영상 추가', 'Add photo or video'],
    [/^(?:Send(?: message)?|(?:메시지 )?보내기)$/i, '보내기', 'Send'],
  ];
  const detailText = [
    [/^(?:Leave chat|채팅\s*나가기)$/i, '채팅 나가기', 'Leave chat'],
    [/^(?:Delete chat|채팅\s*삭제)$/i, '채팅 삭제', 'Delete chat'],
  ];

  function translatedControlText(value, choices) {
    return choices.find(([pattern]) => pattern.test(value.trim()))?.[chatLanguage === 'ko' ? 1 : 2];
  }

  function translateControlLabels(element, choices) {
    for (const attribute of ['aria-label', 'title']) {
      const current = element.getAttribute(attribute);
      const next = current && translatedControlText(current, choices);
      if (next && current !== next) element.setAttribute(attribute, next);
    }
  }

  function translateSingleText(element, choices) {
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    let text = null;
    while (walker.nextNode()) {
      const node = walker.currentNode;
      if (!node.nodeValue.trim() || node.parentElement.closest('svg')) continue;
      if (text) return;
      text = node;
    }
    const next = text && translatedControlText(text.nodeValue, choices);
    if (next) setNodeText(text, next);
  }

  function localizeComposer(input) {
    const choices = [[composerPlaceholder, '메시지 입력…', 'Message…']];
    for (const attribute of ['placeholder', 'aria-placeholder', 'data-placeholder']) {
      const current = input.getAttribute(attribute);
      const next = current && translatedControlText(current, choices);
      if (next && current !== next) input.setAttribute(attribute, next);
    }
    translateControlLabels(input, choices);
    const composer = input.closest('.onlydm-chat-composer');
    if (!composer) return;
    for (const label of composer.querySelectorAll('[aria-hidden="true"]')) {
      if (!label.contains(input) && !input.contains(label) && label.childNodes.length === 1)
        translateSingleText(label, choices);
    }
    for (const control of composer.querySelectorAll('button, [role="button"], svg[aria-label]')) {
      if (input.contains(control)) continue;
      translateControlLabels(control, composerText);
      if (control.localName !== 'svg') translateSingleText(control, composerText);
    }
  }

  function localizeDetails(panel) {
    for (const control of panel.querySelectorAll('button, [role="button"]')) {
      if (control.closest('a[href]') || control.querySelector('a[href], button, [role="button"]')) continue;
      translateControlLabels(control, detailText);
      translateSingleText(control, detailText);
    }
  }

  function localizeUnreadDividers(list) {
    if (!list) return;
    for (const separator of list.querySelectorAll('[role="separator"]')) {
      const message = separator.closest('[role="row"], [role="presentation"], [data-message-id]');
      if (message && message !== list && list.contains(message)) continue;
      translateControlLabels(separator, unreadDividerCopy);
      translateSingleText(separator, unreadDividerCopy);
    }

    // A roleless divider is a dedicated strip in the timeline. Centering alone
    // also matches an ordinary message whose body happens to be "New messages".
    const bounds = list.getBoundingClientRect();
    if (!bounds.width) return;
    for (const strip of list.children) {
      const label = strip.firstElementChild;
      if (strip.localName !== 'div' || strip.hasAttribute('role') || strip.hasAttribute('data-message-id')
          || strip.children.length !== 1 || label.localName !== 'span' || label.childNodes.length !== 1
          || label.firstChild.nodeType !== Node.TEXT_NODE || !unreadDividerText.test(plainText(strip))) continue;
      const layout = getComputedStyle(strip);
      if (layout.display !== 'flex' || layout.justifyContent !== 'center') continue;
      const range = document.createRange();
      range.selectNodeContents(label.firstChild);
      const box = range.getBoundingClientRect();
      if (!box.width || Math.abs(box.left + box.width / 2 - bounds.left - bounds.width / 2) > 10) continue;
      translateControlLabels(strip, unreadDividerCopy);
      translateControlLabels(label, unreadDividerCopy);
      translateSingleText(label, unreadDividerCopy);
    }
  }

  function openExternalLink(event) {
    if (!event.isTrusted || (event.type === 'click' ? event.button !== 0 : event.button !== 1)) return;
    const link = event.target?.closest?.('a[href]:not([download])');
    if (!link || !messageList()?.contains(link)) return;
    const href = link.getAttribute('href')?.trim();
    if (!href || href.startsWith('#')) return;
    let url;
    try { url = new URL(href, document.baseURI); } catch (_) { return; }
    if (!/^https?:$/.test(url.protocol) || url.username || url.password || url.href.length > 8192) return;
    if (url.origin === location.origin && url.pathname === location.pathname) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    if ({{(forwardExternalLinks ? "true" : "false")}}) {
      post({ type: 'open-external-link', href: url.href });
    } else {
      // WebView2 verifies the browser's user gesture before opening the default browser.
      window.open(url.href, 'onlydm-external-link');
    }
  }

  document.addEventListener('click', openExternalLink, true);
  document.addEventListener('auxclick', openExternalLink, true);

  // The conversation column is the lowest ancestor shared by the message list and
  // the composer. Climbing from the composer alone picks a node that excludes the
  // messages, which then get hidden along with the rest of Instagram.
  function callControl() {
    return callButton('voice') || callButton('video') || infoButton();
  }

  // The column must also contain the conversation header, otherwise isolating the
  // messages hides the call buttons that live there.
  function conversationContainer() {
    const list = messageList();
    const input = inputElement();
    if (!list || !input) return null;

    const chainOf = (node) => {
      const chain = new Set();
      for (let current = node; current; current = current.parentElement) chain.add(current);
      return chain;
    };

    let shared = chainOf(list);
    for (const node of [input, callControl()]) {
      if (!node) continue;
      const chain = chainOf(node);
      shared = new Set([...shared].filter((element) => chain.has(element)));
    }

    for (let node = list; node; node = node.parentElement) {
      if (shared.has(node)) return node;
    }
    return null;
  }

  function conversationHeader(conversation, list, input) {
    let header = infoButton() || callControl();
    if (header && conversation.contains(header) && !list.contains(header)
        && !header.contains(list) && !header.contains(input)) {
      while (header.parentElement && header.parentElement !== conversation
             && !header.parentElement.contains(list) && !header.parentElement.contains(input)) {
        header = header.parentElement;
      }
      return header;
    }
    const semantic = conversation.querySelector('header');
    return semantic && !semantic.contains(list) && !semantic.contains(input) ? semantic : null;
  }

  function fitChatLayout(conversation, list, input) {
    let stack = list.parentElement;
    while (stack && !stack.contains(input)) stack = stack.parentElement;
    if (!stack) return;
    const branch = (node) => {
      while (node && node.parentElement !== stack) node = node.parentElement;
      return node;
    };
    const history = branch(list);
    const composer = branch(input);
    if (!history || !composer || history === composer) return;

    for (let element = stack; element && element !== conversation; element = element.parentElement)
      element.classList.add('onlydm-chat-fill');
    stack.classList.add('onlydm-chat-stack');
    history.classList.add('onlydm-chat-history');
    composer.classList.add('onlydm-chat-composer');
    let pill = input.parentElement;
    while (pill !== composer && !pill.querySelector('[role="button"], button')) pill = pill.parentElement;
    // The native outline is on a wrapper outside the row of controls.
    for (let node = pill; node !== composer; node = node.parentElement) {
      if (node.classList.contains('onlydm-compose-pill') || parseFloat(getComputedStyle(node).borderTopWidth) > 0) {
        pill = node;
        break;
      }
    }
    pill.classList.add('onlydm-compose-pill');
  }

  function styleBubbles(conversation) {
    const rect = conversation.getBoundingClientRect();
    if (rect.width < 140) return false;
    const mid = rect.left + rect.width / 2;
    for (const bubble of messageList()?.querySelectorAll('div[role="presentation"]') ?? []) {
      const background = getComputedStyle(bubble).backgroundColor;
      if (!background || background === 'transparent' || background === 'rgba(0, 0, 0, 0)') continue;
      const b = bubble.getBoundingClientRect();
      if (b.width < 20 || b.width > rect.width * .85) continue;
      const outgoing = b.left + b.width / 2 > mid;
      bubble.style.setProperty('background', outgoing ? palette.outgoing : palette.incoming, 'important');
      const ink = outgoing ? palette.outgoingText : palette.incomingText;
      bubble.style.setProperty('color', ink, 'important');
      for (const text of bubble.querySelectorAll('span, div')) {
        text.style.setProperty('color', ink, 'important');
      }
    }
    return true;
  }

  function holdsOverlay(element) {
    if (!element || element.nodeType !== 1) return false;
    if (element.getAttribute?.('role') === 'dialog') return true;
    return !!element.querySelector?.('[role="dialog"]');
  }

  // textContent, not innerText: the panel is still hidden by our own isolation the
  // first time we look for it, and innerText reads empty for hidden elements.
  function plainText(node) {
    try { return String(node.textContent || '').normalize('NFC').replace(/\s+/g, ' ').trim(); }
    catch (_) { return ''; }
  }

  function detailsPanelAnchor() {
    if (detailsAnchor && document.contains(detailsAnchor)) return detailsAnchor;
    detailsAnchor = Array.from(document.querySelectorAll('[role="button"], button'))
      .find((node) => !node.closest('dialog, [role="dialog"], [role="alertdialog"]')
        && /^(채팅\s*(삭제|나가기)|(delete|leave)\s*chat)$/i.test(plainText(node))) || null;
    return detailsAnchor;
  }

  const panelStyle = () => ({
    position: 'fixed', top: '0', right: '0', bottom: '0', left: 'auto',
    width: 'min(320px, 100%)', 'max-width': '100%', 'z-index': '2147483000',
    background: palette.background, color: palette.text,
    'border-left': `1px solid ${palette.border}`,
    'box-shadow': '-10px 0 28px rgba(0, 0, 0, .28)', overflow: 'auto', display: 'block',
  });

  // The panel's own root: the highest ancestor of its controls that still leaves the
  // conversation outside. Floating anything above that would take the conversation
  // with it, which is what squeezed the messages into a corner.
  function detailsRoot(anchor, conversation) {
    let node = anchor;
    while (node.parentElement && node.parentElement !== document.body
           && !node.parentElement.contains(conversation)) node = node.parentElement;
    return node.contains(conversation) ? null : node;
  }

  // Left in the flex row the panel squeezes the conversation sideways; lifting it out
  // of flow slides it over the right edge instead.
  function floatPanel(element) {
    if (detailsPanel && detailsPanel !== element) dropPanel();
    detailsPanel = element;
    for (const [name, value] of Object.entries(panelStyle())) {
      element.style.setProperty(name, value, 'important');
    }
  }

  function dropPanel() {
    if (!detailsPanel) return;
    for (const name of Object.keys(panelStyle())) detailsPanel.style.removeProperty(name);
    detailsPanel = null;
  }

  // Blocking, reporting, adding people and Instagram's own nickname belong to
  // Instagram, not to a DM client. Every action is judged on its own label: a group
  // splits them across separate lists, so folding away one list left the rest showing.
  function trimDetails(panelRoot) {
    const actions = Array.from(panelRoot.querySelectorAll('[role="button"], button'))
      .filter((button) => {
        const label = plainText(button);
        return label && label.length <= 24 && !button.querySelector('[role="button"], button');
      });
    // If nothing matches, Instagram has renamed these controls: leave them alone
    // rather than handing back an empty panel.
    if (!actions.some((button) => detailsKeep.test(plainText(button)))) return;

    for (const button of actions) {
      if (detailsKeep.test(plainText(button))) continue;
      // Hide the row the label sits in, not the bare label, or an empty row is left
      // behind. Anything holding more text than the label itself is someone else's row.
      let row = button;
      while (row.parentElement && row.parentElement !== panelRoot
             && plainText(row.parentElement) === plainText(button)) row = row.parentElement;
      row.style.setProperty('display', 'none', 'important');
    }
  }

  // A one-to-one conversation carries the other person's profile link in its header;
  // a group has none there, and links inside messages sit far below it. The handle is
  // what a local nickname hangs off, so both places rename the same person.
  let personPosted = false;

  function headerPerson(conversation, header) {
    if (header) {
      for (const link of header.querySelectorAll('a[href]')) {
        const handle = linkHandle(link);
        if (handle) return handle;
      }
      return '';
    }
    const top = conversation.getBoundingClientRect().top;
    for (const link of conversation.querySelectorAll('a[href]')) {
      let path = '';
      try { path = new URL(link.href, location.href).pathname; } catch (_) { continue; }
      if (!/^\/[^\/]+\/$/.test(path)) continue;
      const rect = link.getBoundingClientRect();
      if (rect.height < 20 || rect.top - top > 64 || rect.top - top < -8) continue;
      return path.split('/').filter(Boolean)[0];
    }
    return '';
  }

  function linkHandle(link) {
    let path = '';
    try { path = new URL(link.href, location.href).pathname; } catch (_) { return ''; }
    return /^\/[^\/]+\/$/.test(path) ? path.split('/').filter(Boolean)[0] : '';
  }

  // Always written from the text Instagram put there, so clearing a name restores it.
  function setNodeText(node, replacement) {
    if (!originalText.has(node)) originalText.set(node, node.nodeValue);
    const next = replacement || originalText.get(node);
    if (node.nodeValue !== next) node.nodeValue = next;
  }

  function applyLocalNames(force) {
    const now = Date.now();
    if (!force && now - lastRename < 1000) return;
    lastRename = now;

    const conversation = document.querySelector('[data-onlydm-chat]');
    if (!conversation) return;
    const title = localNames.title || '';
    const shown = localNames.shown || '';

    // Member rows carry the account in their link, and their first line is the name.
    const panel = detailsPanel;
    if (!panel) return;
    for (const node of panel.querySelectorAll('a[href]')) {
      const handle = linkHandle(node);
      if (!handle) continue;
      const walker = document.createTreeWalker(node, NodeFilter.SHOW_TEXT);
      for (let text = walker.nextNode(); text; text = walker.nextNode()) {
        if (!(text.nodeValue || '').trim()) continue;
        setNodeText(text, localNames.people[handle] || '');
        break;
      }
    }

    // The panel repeats the conversation's name at the top.
    if (!title) return;
    for (const element of panel.querySelectorAll('span, h1, h2, div')) {
      if (element.children.length || !element.firstChild) continue;
      const original = originalText.has(element.firstChild)
        ? originalText.get(element.firstChild)
        : element.firstChild.nodeValue;
      if ((original || '').trim() !== title) continue;
      setNodeText(element.firstChild, shown && shown !== title ? shown : '');
    }
  }

  function isolateConversation() {
    ensureStyle();
    const details = infoOpen ? detailsPanelAnchor() : null;
    if (!details) dropPanel();

    const conversation = conversationContainer();
    if (!conversation) return false;
    // Moving to another conversation leaves the old marks pointing at the wrong rows.
    if (lastConversation && lastConversation !== conversation) {
      for (const marked of document.querySelectorAll('.onlydm-solo, .onlydm-branch')) {
        marked.classList.remove('onlydm-solo', 'onlydm-branch');
      }
    }
    if (lastConversation !== conversation) {
      bubbleLayout.disconnect();
      lastConversation = conversation;
      bubbleLayout.observe(conversation);
    }
    conversation.dataset.onlydmChat = '1';
    const panelRoot = details ? detailsRoot(details, conversation) : null;
    let current = conversation;
    while (current?.parentElement && current !== document.body) {
      // Instagram's hidden top bar still shortens an ancestor and clips the composer.
      current.classList.add('onlydm-chat-fill');
      current.parentElement.classList.add('onlydm-solo');
      for (const sibling of current.parentElement.children) {
        // The details panel opens as a sibling of the conversation column, and a call
        // opens as an overlay next to it; hiding either is what made them never appear.
        sibling.classList.toggle(
          'onlydm-branch',
          sibling === current || holdsOverlay(sibling) || (panelRoot && sibling.contains(panelRoot)));
      }
      current.style.setProperty('width', '100%', 'important');
      current.style.setProperty('min-width', '0', 'important');
      current.style.setProperty('max-width', 'none', 'important');
      current.style.setProperty('flex', '1 1 auto', 'important');
      current.style.setProperty('margin', '0', 'important');
      current = current.parentElement;
    }
    if (panelRoot) floatPanel(panelRoot); else dropPanel();
    if (panelRoot) {
      trimDetails(panelRoot);
      localizeDetails(panelRoot);
    }
    // While the panel is open its rows are rebuilt often, and a throttled pass that
    // arrived before it mounted used to be the only one it ever got.
    applyLocalNames(!!panelRoot);
    document.body.style.setProperty('margin', '0', 'important');
    document.body.style.setProperty('overflow', 'hidden', 'important');
    const list = messageList();
    const input = inputElement();
    const header = conversationHeader(conversation, list, input);
    const titleCandidates = Array.from((header || conversation).querySelectorAll(header ? 'h1, h2, span' : 'header h1, header h2, header span, h1, h2'))
      .map(plainText)
      .filter((value) => value && value.length < 80);
    if (titleCandidates.length) post({ type: 'thread-title', title: titleCandidates[0] });
    if (!personPosted) {
      const handle = headerPerson(conversation, header);
      if (handle) {
        personPosted = true;
        post({ type: 'thread-person', handle });
      }
    }
    if (header) header.dataset.onlydmChatHeader = '1';
    fitChatLayout(conversation, list, input);
    localizeComposer(input);
    localizeUnreadDividers(list);
    updateVideoViewer(list);
    // The hidden Electron view may have no layout until the host makes it visible.
    // Show its themed surface while waiting for bounds to color the message rows.
    conversation.classList.toggle('onlydm-bubbles-pending', !styleBubbles(conversation));
    if (!readyPosted) {
      readyPosted = true;
      post({ type: 'chat-ready' });
    }
    const controls = { voice: !!callButton('voice'), video: !!callButton('video'), info: !!infoButton() };
    const signature = JSON.stringify(controls);
    if (signature !== lastControls) {
      lastControls = signature;
      post({ type: 'chat-controls', ...controls });
    }
    return true;
  }

  function attachObserver() {
    if (observer || !document.documentElement) return;
    observer = new MutationObserver((mutations) => {
      if (!mutations.some(({ type, target }) => {
        if (type === 'childList') return true;
        if (type === 'characterData') return unreadDividerText.test(target.nodeValue.trim()) && messageList()?.contains(target);
        return lastConversation?.contains(target) && !!target.closest('.onlydm-chat-composer, [role="separator"]')
          || detailsPanel?.contains(target) || videoViewer?.close?.contains(target);
      })) return;
      clearTimeout(timer);
      timer = setTimeout(() => {
        try { isolateConversation(); } catch (error) { reportProjectionError('render', error); }
      }, 80);
    });
    observer.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true,
      attributeFilter: ['aria-label', 'title', 'placeholder', 'aria-placeholder', 'data-placeholder'] });
  }

  function startChatProjection() {
    try {
      attachObserver();
      isolateConversation();
      let retryCount = 0;
      const retry = setInterval(() => {
        try {
          const found = isolateConversation();
          retryCount += 1;
          if (found || retryCount >= 30) clearInterval(retry);
        } catch (error) {
          clearInterval(retry);
          reportProjectionError('retry', error);
        }
      }, 500);
    } catch (error) {
      reportProjectionError('start', error);
    }
  }

  function visibleDialog(selector = modalSelector) {
    return Array.from(document.querySelectorAll(selector))
      .findLast(node => node.getClientRects().length && getComputedStyle(node).visibility === 'visible');
  }

  function dialogClose(portal) {
    return Array.from(portal?.querySelectorAll('[aria-label="닫기"], [aria-label="Close" i]') || [])
      .map(label => label.closest('button, [role="button"]'))
      .find(button => button?.getClientRects().length && getComputedStyle(button).visibility === 'visible');
  }

  function updateVideoViewer(list) {
    const dialog = visibleDialog() || visibleDialog('[role="dialog"]:has(video)');
    const portal = dialog?.closest(modalPortalSelector) || dialog;
    const closeControl = dialogClose(portal);
    if (closeControl) {
      const choices = [[/^(?:닫기|Close)$/i, '닫기', 'Close']];
      translateControlLabels(closeControl, choices);
      for (const icon of closeControl.querySelectorAll('svg[aria-label]')) translateControlLabels(icon, choices);
    }
    const editing = portal?.querySelector('input[type="file"], textarea, [contenteditable="true"], [role="textbox"], form button[type="submit"]');
    const videos = Array.from(portal?.querySelectorAll('video') || [])
      .filter(video => !list?.contains(video) && video.getClientRects().length);
    const playing = videos.filter(video => video.videoWidth && !video.paused);
    const isPreview = dialog && (videoViewer?.dialog === dialog || performance.now() - lastHistoryClick < 5000
      || /^(?:reels?|릴스)$/i.test(dialog.getAttribute('aria-label') || ''));
    const player = isPreview && !editing && (videos.length === 1 ? videos[0] : playing.length === 1 ? playing[0] : null);
    const close = player && closeControl;
    if (videoViewer) {
      if (videoViewer.player === player && videoViewer.portal === portal && videoViewer.close === close) return;
      videoViewer.portal.removeAttribute('data-onlydm-video-viewer');
      videoViewer.player.removeAttribute('data-onlydm-video-player');
      videoViewer.player.controls = videoViewer.controls;
      videoViewer.close.removeAttribute('data-onlydm-video-close');
      videoViewer = null;
    }
    if (!player || !close) return;
    videoViewer = { dialog, portal, player, close, controls: player.controls };
    portal.dataset.onlydmVideoViewer = '';
    player.dataset.onlydmVideoPlayer = '';
    close.dataset.onlydmVideoClose = '';
    player.controls = true;
  }

  document.addEventListener('loadedmetadata', (event) => {
    const list = messageList();
    if (event.target instanceof HTMLVideoElement && !list?.contains(event.target)) updateVideoViewer(list);
  }, true);

  function handleEscape() {
    const dialog = visibleDialog() || (videoViewer?.dialog.getClientRects().length ? videoViewer.dialog : null);
    if (dialog) {
      const portal = dialog.closest(modalPortalSelector) || dialog;
      const close = dialogClose(portal);
      if (!close?.getClientRects().length) return false;
      close.click();
    } else if (infoOpen) {
      infoButton()?.click();
    } else {
      post({ type: 'close-window' });
    }
    return true;
  }

  document.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape' || event.isComposing) return;
    if (event.repeat || handleEscape()) {
      event.preventDefault();
      event.stopPropagation();
    }
  }, true);

  // Toggling the details panel shows it beside the conversation, trimmed to the
  // rename and leave/delete rows.
  function infoButton() {
    return chatHeaderButton(infoLabels);
  }

  document.addEventListener('click', (event) => {
    const target = event.target;
    if (!videoViewer) lastHistoryClick = messageList()?.contains(target) ? performance.now() : -Infinity;
    const clicked = target?.closest?.(chatButtons);
    if ((clicked?.matches(infoLabels) || clicked?.querySelector(infoLabels)) && clicked === infoButton()) {
      infoOpen = !infoOpen;
      detailsAnchor = null;
      lastRename = 0;
      // The panel mounts a beat after the click, so this looks a few times.
      for (const delay of [0, 40, 120, 300, 700]) {
        setTimeout(() => {
          try { isolateConversation(); } catch (error) { reportProjectionError('info', error); }
        }, delay);
      }
      return;
    }
    if (!infoOpen) return;

    if (detailsPanel?.contains(target)) {
      // Member rows are profile links. Following one would leave the conversation, so
      // the click stops here.
      const link = target.closest?.('a[href]');
      if (link && !/^\/direct\//.test(new URL(link.href, location.href).pathname)) {
        event.preventDefault();
        event.stopPropagation();
      }
      return;
    }
    // Clicking the conversation closes the panel, the way a side sheet behaves.
    infoButton()?.click();
  }, true);

  // Stretching the conversation to fill a narrow window can leave the header controls
  // at zero size, where a bare .click() may be ignored. The control is scrolled into
  // view and driven with a full pointer sequence.
  function callButton(mode) {
    const selector = mode === 'video'
      ? '[aria-label="영상 통화"], [aria-label="Video call" i]'
      : '[aria-label="음성 통화"], [aria-label="Audio call" i], [aria-label="Voice call" i]';
    return chatHeaderButton(selector);
  }

  function startCall(mode) {
    const button = callButton(mode);
    if (!button) {
      reportProjectionError('call', 'Call control not found');
      return;
    }

    try { button.scrollIntoView({ block: 'center', inline: 'center' }); } catch (_) { }

    const rect = button.getBoundingClientRect();
    const x = rect.width ? rect.left + rect.width / 2 : 0;
    const y = rect.height ? rect.top + rect.height / 2 : 0;
    const options = { bubbles: true, cancelable: true, view: window, clientX: x, clientY: y };

    // One activation only. Dispatching the sequence and then calling click() again
    // counted as two presses, which opened two call windows.
    for (const type of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click']) {
      const Event = type.startsWith('pointer') ? PointerEvent : MouseEvent;
      try { button.dispatchEvent(new Event(type, options)); } catch (_) { }
    }

    post({ type: 'call-started', mode, width: Math.round(rect.width), height: Math.round(rect.height) });
  }

  window.chrome?.webview?.addEventListener('message', (event) => {
    if (event.data?.type === 'names') {
      localNames = {
        title: event.data.title || '',
        shown: event.data.shown || '',
        people: event.data.people || {},
      };
      try { applyLocalNames(true); } catch (error) { reportProjectionError('names', error); }
      return;
    }
    if (event.data?.type === 'start-call') { startCall(event.data.mode); return; }
    if (event.data?.type === 'toggle-info') { infoButton()?.click(); return; }
    if (event.data?.type === 'escape') { handleEscape(); return; }
    if (event.data?.type !== 'set-theme' || !event.data.palette) return;
    if (event.data.language === 'ko' || event.data.language === 'en') chatLanguage = event.data.language;
    Object.assign(palette, event.data.palette);
    document.getElementById(marker)?.remove();
    ensureStyle();
    try { isolateConversation(); } catch (error) { reportProjectionError('theme', error); }
  });

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', startChatProjection, { once: true });
  } else {
    startChatProjection();
  }
})();
""";
    }
}
