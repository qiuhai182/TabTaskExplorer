/*
 * TabTaskExplorer 内置浏览器启动脚本：文档创建时注入（必须注册在 DarkReader 脚本之后）。
 * 负责：全链路防白闪（不透明主题遮罩 + 根背景 + DarkReader 文档创建期启用）、
 * 程序主题强制换色、浅色强制变换、禁图/广告元素隐藏、消息桥。
 * 配置通过 window.__TTE_THEME__ 注入（首次注册与主题变化后的覆盖脚本都会更新）。
 */
(function () {
  'use strict';
  var DEFAULT_THEME = {
    isDark: true,
    background: '#191919',
    text: '#E8E8E8',
    accent: '#4CC2FF',
    scrollbar: '#515151',
    border: '#515151',
    lightBackground: '#FFFFFF',
    lightText: '#1C1C1C'
  };

  var state = {
    theme: null,
    restoreOriginal: false,
    blockImages: false,
    adSelectors: [],
    coverPending: false,
    readyPhase: false,
    prePhaseApplied: false,
    appliedKey: '',
    darkReaderKey: ''
  };

  function normalizeTheme(t) {
    var result = {};
    for (var key in DEFAULT_THEME) {
      if (Object.prototype.hasOwnProperty.call(DEFAULT_THEME, key)) {
        result[key] = (t && t[key] !== undefined && t[key] !== null) ? t[key] : DEFAULT_THEME[key];
      }
    }
    return result;
  }

  function themeSignature(t) {
    return JSON.stringify([
      !!t.isDark, t.background, t.text, t.accent, t.scrollbar, t.border,
      t.lightBackground, t.lightText
    ]);
  }

  state.theme = normalizeTheme(window.__TTE_THEME__);
  try { console.log('[TTE] bootstrap IIFE start', { hasTheme: !!window.__TTE_THEME__, readyState: document.readyState, isDark: state.theme.isDark }); } catch (e) { }

  function ensureStyle(id) {
    var el = document.getElementById(id);
    if (!el) {
      el = document.createElement('style');
      el.id = id;
      el.setAttribute('data-tte', '1');
      var parent = document.head || document.documentElement;
      if (parent) {
        parent.appendChild(el);
      }
    }
    return el;
  }

  function removeStyle(id) {
    var el = document.getElementById(id);
    if (el && el.parentNode) {
      el.parentNode.removeChild(el);
    }
  }

  // 首帧保护：文档解析期间用不透明主题色遮罩覆盖视口，DOMContentLoaded 完成换色后再移除。
  // 遮罩只用于视觉过渡，不拦截事件，也不会被页面样式穿透（行内 !important 固定）。
  function ensureThemeCover(theme) {
    var root = document.documentElement;
    if (!root) { return null; }
    var cover = document.getElementById('tte-theme-cover');
    if (!cover) {
      cover = document.createElement('div');
      cover.id = 'tte-theme-cover';
      cover.setAttribute('data-tte', '1');
      var style = cover.style;
      style.setProperty('position', 'fixed', 'important');
      style.setProperty('left', '0', 'important');
      style.setProperty('top', '0', 'important');
      style.setProperty('right', '0', 'important');
      style.setProperty('bottom', '0', 'important');
      style.setProperty('width', '100vw', 'important');
      style.setProperty('height', '100vh', 'important');
      style.setProperty('z-index', '2147483647', 'important');
      style.setProperty('pointer-events', 'none', 'important');
      style.setProperty('display', 'block', 'important');
      style.setProperty('transition', 'none', 'important');
      style.setProperty('margin', '0', 'important');
      style.setProperty('padding', '0', 'important');
      style.setProperty('border', '0', 'important');
      root.appendChild(cover);
    }
    var background = state.restoreOriginal ? (theme.lightBackground || '#FFFFFF') : theme.background;
    cover.style.setProperty('background-color', background, 'important');
    return cover;
  }

  function setThemeCoverColor(theme) {
    var cover = document.getElementById('tte-theme-cover');
    if (!cover) { return; }
    var background = state.restoreOriginal ? (theme.lightBackground || '#FFFFFF') : theme.background;
    cover.style.setProperty('background-color', background, 'important');
  }

  function removeThemeCover() {
    try {
      var cover = document.getElementById('tte-theme-cover');
      if (cover && cover.parentNode) {
        cover.parentNode.removeChild(cover);
      }
    } catch (e) { }
  }

  function parseColorLuminance(color) {
    if (!color) { return -1; }
    var match = color.match(/rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)(?:\s*,\s*([\d.]+))?\s*\)/i);
    if (!match) { return -1; }
    var alpha = match[4] === undefined ? 1 : parseFloat(match[4]);
    if (alpha < 0.2) { return -1; }
    var r = parseInt(match[1], 10) / 255;
    var g = parseInt(match[2], 10) / 255;
    var b = parseInt(match[3], 10) / 255;
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }

  // 检测页面是否为原生深色页（用于浅色强制变换）
  function detectDarkPage() {
    // 检测期间临时移除启动根背景，避免强制浅色底掩盖页面自身的 html 背景
    var boot = document.getElementById('tte-boot-style');
    var bootParent = boot ? boot.parentNode : null;
    var bootNext = boot ? boot.nextSibling : null;
    if (boot && bootParent) {
      bootParent.removeChild(boot);
    }
    try {
      var total = 0;
      var weight = 0;
      var rootLum = parseColorLuminance(getComputedStyle(document.documentElement).backgroundColor);
      var bodyLum = document.body ? parseColorLuminance(getComputedStyle(document.body).backgroundColor) : -1;
      if (rootLum >= 0) { total += rootLum * 3; weight += 3; }
      if (bodyLum >= 0) { total += bodyLum * 4; weight += 4; }
      var nodes = document.querySelectorAll('body > *, main, article, section, div, header, nav');
      var limit = Math.min(nodes.length, 120);
      for (var i = 0; i < limit; i++) {
        var node = nodes[i];
        if (node.getAttribute && node.getAttribute('data-tte') === '1') { continue; }
        var rect = node.getBoundingClientRect ? node.getBoundingClientRect() : null;
        if (!rect || rect.width * rect.height < 4000) { continue; }
        var lum = parseColorLuminance(getComputedStyle(node).backgroundColor);
        if (lum >= 0) { total += lum; weight += 1; }
      }
      if (weight === 0) { return false; }
      return (total / weight) < 0.42;
    } catch (e) {
      return false;
    } finally {
      if (boot && bootParent) {
        if (bootNext && bootNext.parentNode === bootParent) {
          bootParent.insertBefore(boot, bootNext);
        } else {
          bootParent.appendChild(boot);
        }
      }
    }
  }

  // 深色原生页翻浅色：DarkReader mode:0（浅色动态变换）。
  // 无论站点自身配色方案如何，一律跟随程序浅色主题；复杂页面可使用“此页临时还原网页原色”手动回退。
  function applyForceLight(theme) {
    if (!detectDarkPage()) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      // 浅色原生页：确保 DarkReader 已关闭
      disableDarkReader();
      return;
    }
    document.documentElement.classList.add('tte-force-light');
    enableDarkReader(theme, 0);
    // 补充 CSS：对图片/视频/Canvas/SVG 做反色（DarkReader 不处理位图资源），
    // 但不再 hue-rotate 避免色相偏移。
    var css = 'html.tte-force-light img,html.tte-force-light video,html.tte-force-light canvas,html.tte-force-light picture,html.tte-force-light svg{filter:invert(1) !important;}';
    ensureStyle('tte-force-light-style').textContent = css;
  }

  // 阅读模式覆盖层同样使用程序主题：主题切换时同步更新已打开的阅读层 CSS 变量
  function syncReaderTheme(t) {
    try {
      var host = document.getElementById('tte-reader-host');
      if (!host) { return; }
      host.style.setProperty('--tte-reader-bg', t.background);
      host.style.setProperty('--tte-reader-fg', t.text);
      host.style.setProperty('--tte-reader-accent', t.accent);
      host.style.setProperty('--tte-reader-border', t.border);
    } catch (e) { }
  }

  function darkReaderOptions(theme, mode) {
    return {
      mode: mode,
      brightness: 100,
      contrast: 100,
      grayscale: 0,
      sepia: 0,
      darkSchemeBackgroundColor: theme.background,
      darkSchemeTextColor: theme.text,
      lightSchemeBackgroundColor: theme.lightBackground || '#FFFFFF',
      lightSchemeTextColor: theme.lightText || '#1C1C1C',
      selectionColor: theme.accent,
      scrollbarColor: theme.scrollbar,
      styleSystemControls: true,
      // 文档尚未可见（隐藏标签/解析阶段）时也立即生成动态样式，配合主题遮罩避免首帧原色
      immediateModify: true
    };
  }

  function enableDarkReader(theme, mode, force) {
    try { console.log('[TTE] enableDarkReader called', { mode: mode, force: !!force, hasDarkReader: !!window.DarkReader }); } catch (e) { }
    if (!window.DarkReader) {
      state.darkReaderKey = '';
      return;
    }
    try {
      // DarkReader 内置 fetcher 默认抛 CORS 错误（嵌入式环境没有扩展权限），
      // 必须替换为 window.fetch 才会发出请求；但 fetch 本身仍受同源策略限制，
      // 跨域 CSS（CDN 主样式表等）需要 WebView2 层面 --disable-web-security 才能绕过。
      try {
        if (typeof window.DarkReader.setFetchMethod === 'function') {
          window.DarkReader.setFetchMethod(window.fetch.bind(window));
        }
      } catch (e) { }
      var options = darkReaderOptions(theme, mode);
      var key = mode + ':' + JSON.stringify(options);
      var isEnabled = false;
      try { isEnabled = !!(window.DarkReader.isEnabled && window.DarkReader.isEnabled()); } catch (e) { }
      if (!force && state.darkReaderKey === key && isEnabled) {
        try { console.log('[TTE] enableDarkReader skipped (idempotent hit)'); } catch (e) { }
        return;
      }
      if (isEnabled) {
        try { console.log('[TTE] enableDarkReader: calling disable first'); } catch (e) { }
        window.DarkReader.disable();
      }
      try { console.log('[TTE] enableDarkReader: calling enable with mode', mode); } catch (e) { }
      window.DarkReader.enable(options);
      state.darkReaderKey = key;
      var nowEnabled = false;
      try { nowEnabled = !!(window.DarkReader.isEnabled && window.DarkReader.isEnabled()); } catch (e) { }
      try { console.log('[TTE] enableDarkReader done, isEnabled=', nowEnabled, 'has darkreader style:', !!document.getElementById('darkreader')); } catch (e) { }
    } catch (e) {
      try { console.log('[TTE] enableDarkReader ERROR:', e); } catch (ex) { }
      state.darkReaderKey = '';
    }
  }

  function disableDarkReader() {
    try {
      if (window.DarkReader && window.DarkReader.isEnabled && window.DarkReader.isEnabled()) {
        window.DarkReader.disable();
      }
    } catch (e) { }
    state.darkReaderKey = '';
  }

  function applyBootStyle(theme) {
    ensureStyle('tte-boot-style').textContent =
      'html{background-color:' + theme.background + ' !important;color-scheme:' + (theme.isDark ? 'dark' : 'light') + ';}';
  }

  function setColorScheme(theme) {
    try {
      document.documentElement.style.colorScheme = theme.isDark ? 'dark' : 'light';
    } catch (e) { }
  }

  // 文档解析阶段（DOMContentLoaded 之前）：只做不透明主题铺垫与遮罩，
  // 深色主题尝试提前启用 DarkReader（因 DOM 尚未完整，fullPhase 会强制重新启用保证生效）；
  // 浅色强制变换等 DOM 可用后在 ready 阶段一次完成。
  function applyPrePhase(theme) {
    setColorScheme(theme);
    if (!document.documentElement) { return; }
    if (state.restoreOriginal) {
      removeThemeCover();
      return;
    }
    ensureThemeCover(theme);
    applyBootStyle(theme);
    // 若遮罩仍在（等待首帧移除），主题切换时同步更新其背景色，避免残留旧主题色
    setThemeCoverColor(theme);
    if (theme.isDark) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      enableDarkReader(theme, 1);
    } else {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      disableDarkReader();
    }
    syncReaderTheme(theme);
  }

  // 完整主题应用（DOMContentLoaded 之后或运行时主题切换）
  function applyFullPhase(theme) {
    setColorScheme(theme);
    if (!document.documentElement) { return; }
    if (state.restoreOriginal) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      removeStyle('tte-boot-style');
      removeThemeCover();
      disableDarkReader();
      syncReaderTheme(theme);
      return;
    }
    applyBootStyle(theme);
    // 若遮罩仍在（等待首帧移除），主题切换时同步更新其背景色，避免残留旧主题色
    setThemeCoverColor(theme);
    if (theme.isDark) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      // DOMContentLoaded 后 DOM 完整，强制重新启用 DarkReader：
      // prePhase 阶段 enable 时 <body> 可能尚未解析，动态样式未真正生效，
      // 全阶段幂等检查会错误跳过，必须在 DOM 完整时重新启用
      enableDarkReader(theme, 1, true);
    } else {
      // 先关闭深色动态样式，再按页面原色判断是否需要翻浅
      disableDarkReader();
      applyForceLight(theme);
    }
    syncReaderTheme(theme);
  }

  function applyTheme(theme, force) {
    try { console.log('[TTE] applyTheme called', { force: !!force, readyPhase: state.readyPhase, restoreOriginal: state.restoreOriginal }); } catch (e) { }
    if (theme) { state.theme = normalizeTheme(theme); }
    var t = state.theme;
    var key = themeSignature(t) + '|' + (state.restoreOriginal ? '1' : '0');
    if (!state.readyPhase) {
      try { console.log('[TTE] applyTheme -> prePhase (readyPhase=false)'); } catch (e) { }
      state.appliedKey = '';
      applyPrePhase(t);
      return;
    }
    if (!force && key === state.appliedKey) {
      try { console.log('[TTE] applyTheme -> SKIP (same key, no force)'); } catch (e) { }
      return;
    }
    try { console.log('[TTE] applyTheme -> fullPhase'); } catch (e) { }
    applyFullPhase(t);
    state.appliedKey = key;
  }

  function broadcastTheme(theme) {
    try {
      var targetTheme = theme || state.theme;
      var frames = window.frames || [];
      for (var i = 0; i < frames.length; i++) {
        try {
          frames[i].postMessage({ __tteThemeMessage: 1, theme: targetTheme }, '*');
        } catch (e) { }
      }
    } catch (e) { }
  }

  // 子框架接收顶层主题广播（仅接受来自父窗口的消息；顶层窗口忽略，避免页面伪造主题）
  window.addEventListener('message', function (event) {
    try {
      if (window.parent === window) { return; }
      var data = event && event.data;
      if (!data || data.__tteThemeMessage !== 1 || !data.theme) { return; }
      if (event.source !== window.parent) { return; }
      applyTheme(data.theme, true);
      broadcastTheme(data.theme);
    } catch (e) { }
  });

  function applyAdblock(selectors, blockImages) {
    state.adSelectors = selectors || [];
    state.blockImages = !!blockImages;
    var parts = [];
    if (state.adSelectors.length > 0) {
      parts.push(state.adSelectors.join(',') + '{display:none !important;}');
    }
    if (state.blockImages) {
      parts.push('img,picture,video{visibility:hidden !important;}');
    }
    if (parts.length === 0) {
      removeStyle('tte-adblock-style');
    } else {
      ensureStyle('tte-adblock-style').textContent = parts.join('\n');
    }
  }

  function send(type, payload) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(JSON.stringify({ channel: 'tte', type: type, payload: payload || {} }));
      }
    } catch (e) { }
  }

  window.__tteTheme = {
    apply: applyTheme,
    broadcast: broadcastTheme,
    setRestoreOriginal: function (value) {
      state.restoreOriginal = !!value;
      applyTheme(state.theme, true);
    },
    getState: function () { return state; }
  };
  window.__tteAdblock = { apply: applyAdblock };
  window.__tteBridge = { send: send };

  // 链接点击行为与主流浏览器一致：
  // 左键点击 <a href> 在新标签打开并切换过去；中键点击在新标签后台打开、当前页不动。
  // 只处理顶层文档；普通页面内部导航（站点自带路由已 preventDefault、页内 #锚点、
  // 带修饰键的点击、download 链接、非 http/https 协议）均交还页面默认行为。
  function resolveLinkUrl(event) {
    if (!event || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return '';
    }
    var node = event.target;
    if (node && (node.nodeType === 3 || node.nodeType === 8)) {
      node = node.parentElement;
    }
    if (!node || typeof node.closest !== 'function') {
      return '';
    }
    var anchor = node.closest('a[href]');
    if (!anchor || anchor.hasAttribute('download')) {
      return '';
    }
    try {
      var url = new URL(anchor.href, location.href);
      if (url.protocol !== 'http:' && url.protocol !== 'https:') {
        return '';
      }
      // 同页 #锚点跳转属于页面内部导航，不弹新标签
      var currentBase = location.href.split('#')[0];
      var targetBase = url.href.split('#')[0];
      if (url.hash && targetBase === currentBase) {
        return '';
      }
      return url.href;
    } catch (e) {
      return '';
    }
  }

  if (window.top === window) {
    // 中键：mousedown 捕获阶段直接处理，阻止自动滚动与随后的 auxclick / NewWindowRequested 重复弹窗
    window.addEventListener('mousedown', function (event) {
      if (event.button !== 1) {
        return;
      }
      var url = resolveLinkUrl(event);
      if (!url) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      send('openLink', { url: url, background: true });
    }, true);
    window.addEventListener('auxclick', function (event) {
      if (event.button === 1 && resolveLinkUrl(event)) {
        event.preventDefault();
        event.stopPropagation();
      }
    }, true);
    window.addEventListener('click', function (event) {
      if (event.button !== 0 || event.defaultPrevented) {
        return;
      }
      var url = resolveLinkUrl(event);
      if (!url) {
        return;
      }
      event.preventDefault();
      send('openLink', { url: url, background: false });
    }, false);
  }

  function onDocumentReady() {
    var hadCover = state.coverPending;
    state.readyPhase = true;
    state.coverPending = false;
    applyTheme(state.theme, true);
    if (hadCover && typeof requestAnimationFrame === 'function') {
      // 延后到下一帧绘制前移除遮罩：让页面 DOMContentLoaded 处理函数与 DarkReader 观察器先完成
      try {
        requestAnimationFrame(function () {
          try { removeThemeCover(); } catch (e) { }
        });
      } catch (e) {
        removeThemeCover();
      }
    } else {
      removeThemeCover();
    }
    if (state.adSelectors.length > 0 || state.blockImages) {
      applyAdblock(state.adSelectors, state.blockImages);
    }
  }

  function applyPrePhaseIfDocumentReady() {
    if (!document.documentElement) { return false; }
    if (state.readyPhase) { return true; }
    if (!state.prePhaseApplied) {
      state.prePhaseApplied = true;
      state.coverPending = true;
      applyTheme(state.theme, true);
    }
    return true;
  }

  state.coverPending = document.readyState === 'loading';
  if (state.coverPending) {
    // 文档创建阶段 <html> 可能尚未创建：先尝试立即铺设；否则监听 document 子节点，
    // 根元素一出现立即铺设主题遮罩与根背景（早于首帧绘制），避免白底/原色闪现。
    if (!applyPrePhaseIfDocumentReady()) {
      if (typeof MutationObserver === 'function') {
        try {
          var rootObserver = new MutationObserver(function () {
            if (applyPrePhaseIfDocumentReady()) {
              try { rootObserver.disconnect(); } catch (e) { }
            }
          });
          rootObserver.observe(document, { childList: true });
        } catch (e) { }
      }
      document.addEventListener('readystatechange', function () {
        if (!state.readyPhase) {
          applyPrePhaseIfDocumentReady();
        }
      });
    }
    document.addEventListener('DOMContentLoaded', onDocumentReady, { once: true });
  } else {
    onDocumentReady();
  }
})();
