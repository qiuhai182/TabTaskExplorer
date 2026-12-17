/*
 * TabTaskExplorer 内置浏览器启动脚本：文档创建时注入。
 * 负责：主题背景防白闪、DarkReader 深色注入、浅色强制变换、禁图/广告元素隐藏、消息桥。
 * 配置通过 window.__TTE_THEME__ 注入（每次导航前由 C# 更新）。
 */
(function () {
  'use strict';
  var state = {
    theme: window.__TTE_THEME__ || { isDark: true, background: '#191919', text: '#E8E8E8', accent: '#4CC2FF', scrollbar: '#515151', border: '#515151' },
    restoreOriginal: false,
    blockImages: false,
    adSelectors: []
  };

  function ensureStyle(id) {
    var el = document.getElementById(id);
    if (!el) {
      el = document.createElement('style');
      el.id = id;
      el.setAttribute('data-tte', '1');
      (document.head || document.documentElement).appendChild(el);
    }
    return el;
  }

  function removeStyle(id) {
    var el = document.getElementById(id);
    if (el && el.parentNode) {
      el.parentNode.removeChild(el);
    }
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
        var rect = node.getBoundingClientRect ? node.getBoundingClientRect() : null;
        if (!rect || rect.width * rect.height < 4000) { continue; }
        var lum = parseColorLuminance(getComputedStyle(node).backgroundColor);
        if (lum >= 0) { total += lum; weight += 1; }
      }
      if (weight === 0) { return false; }
      return (total / weight) < 0.42;
    } catch (e) {
      return false;
    }
  }

  // Per-site exceptions: known dark-themed app pages.
  // These sites have their own dark/light toggle or are designed to stay dark.
  // We preserve their original colors instead of forcing light.
  var FORCE_LIGHT_EXCEPTIONS = [
    'github.com',
    'discord.com',
    'stackoverflow.com',
    'notion.so',
    'vscode.dev',
    'chatgpt.com',
    'claude.ai',
    'x.com',
    'twitter.com'
  ];

  function isForceLightException() {
    try {
      var host = location.hostname.toLowerCase();
      for (var i = 0; i < FORCE_LIGHT_EXCEPTIONS.length; i++) {
        var exc = FORCE_LIGHT_EXCEPTIONS[i];
        if (host === exc || host.endsWith('.' + exc)) {
          return true;
        }
      }
    } catch (e) {}
    return false;
  }

  function applyForceLight(theme) {
    if (isForceLightException()) {
      // 例外站点：不强制，还原原色
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      if (window.DarkReader && window.DarkReader.isEnabled && window.DarkReader.isEnabled()) {
        try { window.DarkReader.disable(); } catch (e) { }
      }
      return;
    }
    if (!detectDarkPage()) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      // 浅色原生页：确保 DarkReader 已关闭
      if (window.DarkReader && window.DarkReader.isEnabled && window.DarkReader.isEnabled()) {
        try { window.DarkReader.disable(); } catch (e) { }
      }
      return;
    }
    document.documentElement.classList.add('tte-force-light');
    // 用 DarkReader mode:0（浅色动态变换）做主要处理。
    // DarkReader 的浅色模式会把所有 CSS 颜色的亮度映射到 lightScheme 背景与文字 pole 之间，
    // 深色背景会被映射到接近白色、亮色文字映射到接近深色——比全局 CSS filter invert+hue-rotate 准确得多。
    if (window.DarkReader) {
      try {
        window.DarkReader.enable({
          mode: 0,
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
          styleSystemControls: true
        });
      } catch (e) {}
    }
    // 补充 CSS：对图片/视频/Canvas/SVG 做反色（DarkReader 不处理位图资源），
    // 但不再 hue-rotate 避免色相偏移。
    var css = 'html.tte-force-light img,html.tte-force-light video,html.tte-force-light canvas,html.tte-force-light picture,html.tte-force-light svg{filter:invert(1) !important;}';
    ensureStyle('tte-force-light-style').textContent = css;
  }

  function applyTheme(theme) {
    if (theme) { state.theme = theme; }
    var t = state.theme;
    try {
      document.documentElement.style.colorScheme = t.isDark ? 'dark' : 'light';
    } catch (e) { }
    if (state.restoreOriginal) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      removeStyle('tte-boot-style');
      if (window.DarkReader && window.DarkReader.isEnabled && window.DarkReader.isEnabled()) {
        try { window.DarkReader.disable(); } catch (e) { }
      }
      return;
    }
    // 防白闪：先固定根背景
    ensureStyle('tte-boot-style').textContent = 'html{background-color:' + t.background + ' !important;}';
    if (t.isDark) {
      document.documentElement.classList.remove('tte-force-light');
      removeStyle('tte-force-light-style');
      if (window.DarkReader) {
        try {
          window.DarkReader.enable({
            mode: 1,
            brightness: 100,
            contrast: 100,
            grayscale: 0,
            sepia: 0,
            darkSchemeBackgroundColor: t.background,
            darkSchemeTextColor: t.text,
            lightSchemeBackgroundColor: t.lightBackground || '#FFFFFF',
            lightSchemeTextColor: t.lightText || '#1C1C1C',
            selectionColor: t.accent,
            scrollbarColor: t.scrollbar,
            styleSystemControls: true
          });
        } catch (e) { }
      }
    } else {
      if (window.DarkReader && window.DarkReader.isEnabled && window.DarkReader.isEnabled()) {
        try { window.DarkReader.disable(); } catch (e) { }
      }
      applyForceLight(t);
    }
  }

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
    setRestoreOriginal: function (value) {
      state.restoreOriginal = !!value;
      applyTheme(state.theme);
    },
    getState: function () { return state; }
  };
  window.__tteAdblock = { apply: applyAdblock };
  window.__tteBridge = { send: send };

  applyTheme(state.theme);
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', function () {
      applyTheme(state.theme);
      if (state.adSelectors.length > 0 || state.blockImages) {
        applyAdblock(state.adSelectors, state.blockImages);
      }
    }, { once: true });
  }
})();
