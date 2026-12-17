/*
 * 阅读模式：使用 Mozilla Readability 提取正文，在当前页面覆盖 Shadow DOM 阅读层。
 * 不跳转页面、不替换原页面 DOM；退出后原页面滚动位置与表单状态保留。
 */
(function () {
  'use strict';
  var HOST_ID = 'tte-reader-host';
  var currentScale = 1;

  function post(type, payload) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(JSON.stringify({ channel: 'tte', type: type, payload: payload || {} }));
      }
    } catch (e) { }
  }

  function sanitizeHtml(html, baseUrl) {
    var doc = new DOMParser().parseFromString(html || '', 'text/html');
    var blocked = doc.querySelectorAll('script,style,link,iframe,object,embed,form,noscript,template,meta');
    for (var i = blocked.length - 1; i >= 0; i--) {
      blocked[i].parentNode.removeChild(blocked[i]);
    }
    var all = doc.body ? doc.body.querySelectorAll('*') : [];
    for (var j = 0; j < all.length; j++) {
      var el = all[j];
      var attrs = Array.prototype.slice.call(el.attributes);
      for (var k = 0; k < attrs.length; k++) {
        var attr = attrs[k];
        var name = attr.name.toLowerCase();
        if (name.indexOf('on') === 0) {
          el.removeAttribute(attr.name);
          continue;
        }
        if (name === 'href' || name === 'src' || name === 'poster') {
          var value = (attr.value || '').trim();
          if (/^(javascript|data|vbscript):/i.test(value)) {
            el.removeAttribute(attr.name);
            continue;
          }
          try {
            el.setAttribute(attr.name, new URL(value, baseUrl).href);
          } catch (e) { }
        }
      }
    }
    return doc.body ? doc.body.innerHTML : '';
  }

  function getTheme() {
    var t = window.__TTE_THEME__ || {};
    return {
      background: t.background || '#191919',
      text: t.text || '#E8E8E8',
      accent: t.accent || '#4CC2FF',
      border: t.border || '#515151',
      isDark: t.isDark !== false
    };
  }

  function buildOverlay(article, baseUrl, theme) {
    var host = document.createElement('div');
    host.id = HOST_ID;
    host.style.cssText = 'all: initial; position: fixed; inset: 0; z-index: 2147483647;';
    host.style.setProperty('--tte-reader-bg', theme.background);
    host.style.setProperty('--tte-reader-fg', theme.text);
    host.style.setProperty('--tte-reader-accent', theme.accent);
    host.style.setProperty('--tte-reader-border', theme.border);
    host.style.setProperty('--tte-reader-scale', String(currentScale));

    var shadow = host.attachShadow({ mode: 'open' });
    var style = document.createElement('style');
    style.textContent = window.__TTE_READER_CSS__ || '';
    shadow.appendChild(style);

    var shell = document.createElement('div');
    shell.className = 'reader-shell';

    var toolbar = document.createElement('div');
    toolbar.className = 'reader-toolbar';

    var back = document.createElement('button');
    back.type = 'button';
    back.textContent = '返回网页';
    back.addEventListener('click', function () { exitReader(); });
    toolbar.appendChild(back);

    var smaller = document.createElement('button');
    smaller.type = 'button';
    smaller.textContent = 'A-';
    smaller.title = '减小字号';
    smaller.addEventListener('click', function () { setFontScale(currentScale - 0.1); });
    toolbar.appendChild(smaller);

    var larger = document.createElement('button');
    larger.type = 'button';
    larger.textContent = 'A+';
    larger.title = '增大字号';
    larger.addEventListener('click', function () { setFontScale(currentScale + 0.1); });
    toolbar.appendChild(larger);

    var spacer = document.createElement('div');
    spacer.className = 'reader-spacer';
    toolbar.appendChild(spacer);

    var hint = document.createElement('span');
    hint.className = 'reader-hint';
    hint.textContent = '阅读模式 · 原页面保持不变';
    toolbar.appendChild(hint);

    shell.appendChild(toolbar);

    var articleEl = document.createElement('article');
    articleEl.className = 'reader-article';
    var heading = document.createElement('h1');
    heading.textContent = article.title || document.title || '未命名文章';
    articleEl.appendChild(heading);
    var meta = document.createElement('div');
    meta.className = 'reader-meta';
    var metaParts = [];
    if (article.byline) { metaParts.push(article.byline); }
    if (article.siteName) { metaParts.push(article.siteName); }
    var minutes = Math.max(1, Math.round((article.length || 0) / 400));
    metaParts.push('约 ' + minutes + ' 分钟阅读');
    meta.textContent = metaParts.join(' · ');
    articleEl.appendChild(meta);

    var content = document.createElement('div');
    content.innerHTML = sanitizeHtml(article.content, baseUrl);
    content.addEventListener('click', function (event) {
      var target = event.target;
      while (target && target.tagName !== 'A') { target = target.parentNode; }
      if (target && target.tagName === 'A') {
        var href = target.getAttribute('href');
        if (href && /^https?:\/\//i.test(href)) {
          event.preventDefault();
          post('readerNavigate', { url: href });
        }
      }
    });
    articleEl.appendChild(content);
    shell.appendChild(articleEl);
    shadow.appendChild(shell);
    return host;
  }

  function exitReader() {
    var host = document.getElementById(HOST_ID);
    if (host && host.parentNode) {
      host.parentNode.removeChild(host);
    }
    post('readerState', { active: false });
  }

  function setFontScale(scale) {
    currentScale = Math.max(0.6, Math.min(2.2, Math.round(scale * 100) / 100));
    var host = document.getElementById(HOST_ID);
    if (host) {
      host.style.setProperty('--tte-reader-scale', String(currentScale));
    }
    post('readerFontScale', { scale: currentScale });
  }

  function enterReader() {
    if (document.getElementById(HOST_ID)) {
      post('readerState', { active: true });
      return true;
    }
    try {
      if (typeof Readability === 'undefined') {
        post('readerFailed', { reason: '阅读提取脚本未加载' });
        return false;
      }
      var clone = document.cloneNode(true);
      var oldHost = clone.querySelector('#' + HOST_ID);
      if (oldHost && oldHost.parentNode) { oldHost.parentNode.removeChild(oldHost); }
      var article = new Readability(clone, { charThreshold: 120 }).parse();
      if (!article || !article.content || !article.textContent || article.textContent.trim().length < 120) {
        post('readerFailed', { reason: '此页面暂不适合阅读模式' });
        return false;
      }
      var host = buildOverlay(article, document.baseURI || location.href, getTheme());
      (document.body || document.documentElement).appendChild(host);
      post('readerState', { active: true });
      return true;
    } catch (error) {
      post('readerFailed', { reason: '阅读模式提取失败：' + (error && error.message ? error.message : String(error)) });
      return false;
    }
  }

  window.__tteReader = {
    enter: enterReader,
    exit: exitReader,
    setFontScale: setFontScale,
    isActive: function () { return !!document.getElementById(HOST_ID); }
  };
})();
