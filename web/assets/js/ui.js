/* ==========================================================================
   拿我纸来 NWZL — 通用 UI
   格式化、Toast、确认框、悬浮提示、分段控件、下拉菜单、快捷键面板
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR = window.DR || {};
  var ui = DR.ui = {};

  /* ── 格式化 ───────────────────────────────────────────────── */

  var ESC = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };

  ui.esc = function (s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return ESC[c]; });
  };

  /** 仅允许相对路径或 http(s) URL，拒绝 javascript:/data:/协议相对路径及控制字符 */
  ui.safeUrl = function (raw) {
    var s = String(raw == null ? '' : raw).trim();
    if (!s || /[\u0000-\u001f\\]/.test(s)) return '';
    if (/^\/\//.test(s)) return '';
    var colon = s.indexOf(':');
    var slash = s.indexOf('/');
    if (colon !== -1 && (slash === -1 || colon < slash)) {
      if (!/^https?:/i.test(s)) return '';
    }
    return s;
  };

  /** 用于 CSS url(...) 的安全 URL（编码引号、括号、反斜杠与空白） */
  ui.safeCssUrl = function (raw) {
    var s = ui.safeUrl(raw);
    if (!s) return '';
    return s.replace(/["'()\\\s]/g, function (ch) { return encodeURIComponent(ch); });
  };

  ui.clamp = function (v, a, b) { return Math.min(b, Math.max(a, v)); };

  function pad(n) { return (n < 10 ? '0' : '') + n; }

  /** 12:34 / 1:02:03 */
  ui.fmtTime = function (sec) {
    sec = Math.max(0, Math.floor(sec || 0));
    var h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    return (h ? h + ':' + pad(m) : String(m)) + ':' + pad(s);
  };

  /** 1.27 GB */
  ui.fmtSize = function (bytes) {
    if (!bytes || bytes <= 0) return '—';
    var units = ['B', 'KB', 'MB', 'GB', 'TB'];
    var i = Math.min(units.length - 1, Math.floor(Math.log(bytes) / Math.log(1024)));
    var v = bytes / Math.pow(1024, i);
    return (i === 0 ? v.toFixed(0) : v >= 100 ? v.toFixed(0) : v >= 10 ? v.toFixed(1) : v.toFixed(2)) + ' ' + units[i];
  };

  ui.fmtDate = function (unixSec) {
    if (!unixSec) return '';
    var d = new Date(unixSec * 1000);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate());
  };

  ui.fmtDateTime = function (unixSec) {
    if (!unixSec) return '';
    var d = new Date(unixSec * 1000);
    return ui.fmtDate(unixSec) + ' ' + pad(d.getHours()) + ':' + pad(d.getMinutes());
  };

  function clock(d) { return pad(d.getHours()) + ':' + pad(d.getMinutes()); }

  /** 刚刚 / 今天 19:20 / 昨天 21:03 / 3 天前 / 12月25日 */
  ui.fmtAgo = function (ms) {
    var d = new Date(ms), now = new Date();
    var diff = (now.getTime() - d.getTime()) / 1000;
    if (diff < 60) return '刚刚';
    if (d.toDateString() === now.toDateString()) return '今天 ' + clock(d);
    var y = new Date(now.getTime());
    y.setDate(now.getDate() - 1);
    if (d.toDateString() === y.toDateString()) return '昨天 ' + clock(d);
    if (diff < 7 * 86400) return Math.floor(diff / 86400) + ' 天前';
    return (d.getMonth() + 1) + '月' + d.getDate() + '日';
  };

  /** 历史分组用的日期标签 */
  ui.dayLabel = function (ms) {
    var d = new Date(ms), now = new Date();
    if (d.toDateString() === now.toDateString()) return '今天';
    var y = new Date(now.getTime());
    y.setDate(now.getDate() - 1);
    if (d.toDateString() === y.toDateString()) return '昨天';
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate());
  };

  /** 6 小时 12 分 / 47 分 12 秒 */
  ui.fmtLong = function (sec) {
    sec = Math.max(0, Math.round(sec || 0));
    var h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    if (h) return h + ' 小时 ' + m + ' 分';
    if (m) return m + ' 分 ' + s + ' 秒';
    return s + ' 秒';
  };

  ui.fmtQuality = function (w, h) {
    if (!w || !h) return '';
    var p = Math.max(w, h);
    if (p >= 3000) return '4K';
    if (p >= 1900) return '1080p';
    if (p >= 1200) return '720p';
    return w + '×' + h;
  };

  ui.fmtBitrate = function (bps) {
    if (!bps) return '';
    return bps >= 1e6 ? (bps / 1e6).toFixed(bps >= 1e7 ? 0 : 1) + ' Mbps' : Math.round(bps / 1e3) + ' Kbps';
  };

  /** 高亮搜索命中的词（返回安全 HTML） */
  ui.highlight = function (text, q) {
    var raw = String(text == null ? '' : text);
    var terms = String(q || '').trim().split(/\s+/).filter(Boolean);
    if (!terms.length) return ui.esc(raw);
    var re = new RegExp('(' + terms.map(function (t) {
      return t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    }).join('|') + ')', 'ig');
    return raw.split(re).map(function (part, i) {
      return i % 2 ? '<mark>' + ui.esc(part) + '</mark>' : ui.esc(part);
    }).join('');
  };

  ui.debounce = function (fn, ms) {
    var t = 0;
    return function () {
      var args = arguments, self = this;
      clearTimeout(t);
      t = setTimeout(function () { fn.apply(self, args); }, ms);
    };
  };

  /** 雪碧图帧：frame → background-position */
  ui.spriteFrame = function (el, v, frame) {
    var cols = v.spriteCols || 8, rows = v.spriteRows || 4, n = v.spriteFrames || cols * rows;
    frame = ui.clamp(frame | 0, 0, n - 1);
    var col = frame % cols, row = Math.floor(frame / cols);
    var safeSprite = ui.safeCssUrl(v.sprite);
    el.style.backgroundImage = safeSprite ? 'url("' + safeSprite + '")' : '';
    el.style.backgroundSize = (cols * 100) + '% ' + (rows * 100) + '%';
    el.style.backgroundPosition =
      (cols > 1 ? (col / (cols - 1)) * 100 : 0) + '% ' + (rows > 1 ? (row / (rows - 1)) * 100 : 0) + '%';
  };

  ui.frameAt = function (v, frac) {
    var n = v.spriteFrames || 0;
    return n ? Math.min(n - 1, Math.floor(ui.clamp(frac, 0, 0.9999) * n)) : 0;
  };

  /** 复制到剪贴板（带旧浏览器兜底） */
  ui.copy = function (text) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      return navigator.clipboard.writeText(text).then(function () { return true; }, function () { return legacyCopy(text); });
    }
    return Promise.resolve(legacyCopy(text));
  };

  function legacyCopy(text) {
    try {
      var ta = document.createElement('textarea');
      ta.value = text;
      ta.setAttribute('readonly', '');
      ta.style.cssText = 'position:fixed;left:-9999px;top:0;opacity:0';
      document.body.appendChild(ta);
      ta.select();
      var ok = document.execCommand('copy');
      ta.remove();
      return ok;
    } catch (e) { return false; }
  }

  /* ── Toast ────────────────────────────────────────────────── */

  var toastHost = null;

  function host() {
    if (!toastHost) {
      toastHost = document.createElement('div');
      toastHost.className = 'toasts';
      toastHost.setAttribute('role', 'status');
      toastHost.setAttribute('aria-live', 'polite');
      document.body.appendChild(toastHost);
    }
    return toastHost;
  }

  ui.toast = function (msg, opts) {
    opts = opts || {};
    var el = document.createElement('div');
    el.className = 'toast glass glass--thick';
    el.innerHTML =
      (opts.icon ? DR.icon(opts.icon) : '') +
      '<span>' + ui.esc(msg) + '</span>' +
      (opts.action ? '<button class="toast__act" type="button">' + ui.esc(opts.action) + '</button>' : '');
    var h = host();
    while (h.children.length >= 4) h.firstChild.remove();
    h.appendChild(el);

    var timer = setTimeout(dismiss, opts.duration || 2800);
    function dismiss() {
      clearTimeout(timer);
      if (!el.isConnected) return;
      el.classList.add('is-out');
      setTimeout(function () { el.remove(); }, 220);
    }
    if (opts.action) {
      el.querySelector('.toast__act').addEventListener('click', function () {
        dismiss();
        if (opts.onAction) opts.onAction();
      });
    }
    return dismiss;
  };

  /* ── 弹窗 ────────────────────────────────────────────────── */

  var activeModal = null;

  function openModal(panelHTML, opts) {
    closeModal(true);
    var m = document.createElement('div');
    m.className = 'modal';
    m.setAttribute('role', 'dialog');
    m.setAttribute('aria-modal', 'true');
    m.innerHTML = '<div class="modal__scrim"></div>' + panelHTML;
    document.body.appendChild(m);
    document.body.classList.add('has-modal');
    activeModal = { el: m, opts: opts || {}, prev: document.activeElement, kind: (opts && opts.kind) || 'modal' };
    m.querySelector('.modal__scrim').addEventListener('click', function () { closeModal(); });
    var focusEl = m.querySelector('[data-autofocus]') || m.querySelector('button');
    if (focusEl) focusEl.focus();
    return m;
  }

  function closeModal(silent) {
    if (!activeModal) return;
    var m = activeModal;
    activeModal = null;
    document.body.classList.remove('has-modal');
    if (!silent && m.opts.onClose) m.opts.onClose();
    m.el.classList.add('is-out');
    setTimeout(function () { m.el.remove(); }, 200);
    if (m.prev && m.prev.focus) { try { m.prev.focus(); } catch (e) { /* 元素可能已不在 */ } }
  }

  ui.modalOpen = function () { return !!activeModal; };
  ui.closeModal = function () { closeModal(); };

  document.addEventListener('keydown', function (e) {
    if (!activeModal) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      closeModal();
      return;
    }
    if (e.key !== 'Tab') return;
    var focusables = Array.prototype.slice.call(
      activeModal.el.querySelectorAll('button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])')
    ).filter(function (n) { return !n.disabled && n.offsetParent !== null; });
    if (!focusables.length) return;
    var first = focusables[0], last = focusables[focusables.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }, true);

  /** 确认框，返回 Promise<boolean> */
  ui.confirm = function (opts) {
    return new Promise(function (resolve) {
      var settled = false;
      function done(v) { if (!settled) { settled = true; resolve(v); } }
      var m = openModal(
        '<div class="modal__panel modal__panel--sm glass glass--thick" role="document">' +
          '<div class="modal__head"><h2 class="modal__title">' + ui.esc(opts.title || '确认') + '</h2></div>' +
          '<p class="modal__text">' + ui.esc(opts.text || '') + '</p>' +
          '<div class="modal__actions">' +
            '<button class="btn btn--ghost" type="button" data-act="cancel">' + ui.esc(opts.cancelText || '取消') + '</button>' +
            '<button class="btn ' + (opts.danger ? 'btn--danger' : 'btn--primary') + '" type="button" data-act="ok" data-autofocus>' +
              ui.esc(opts.confirmText || '确定') + '</button>' +
          '</div>' +
        '</div>',
        { onClose: function () { done(false); } }
      );
      m.querySelector('[data-act="cancel"]').addEventListener('click', function () { done(false); closeModal(); });
      m.querySelector('[data-act="ok"]').addEventListener('click', function () { done(true); closeModal(); });
    });
  };

  /* ── 快捷键面板 ──────────────────────────────────────────── */

  var SHORTCUTS = [
    { title: '播放', rows: [
      ['播放 / 暂停', ['Space', 'K']],
      ['快退 / 快进 5 秒', ['←', '→']],
      ['快退 / 快进 10 秒', ['Shift', '← →']],
      ['音量增减', ['↑', '↓']],
      ['静音', ['M']],
      ['逐帧后退 / 前进', [',', '.']],
      ['跳到 0% – 90%', ['0', '…', '9']],
      ['开头 / 结尾', ['Home', 'End']]
    ] },
    { title: '剧集', rows: [
      ['下一集', ['N']],
      ['上一集', ['Shift', 'N']],
      ['自动连播开关', ['A']],
      ['收藏 / 取消收藏', ['S']],
      ['随机播放', ['R']]
    ] },
    { title: '片段与书签', rows: [
      ['设置 A-B 循环起点', ['[']],
      ['设置 A-B 循环终点', [']']],
      ['清除 A-B 循环', ['\\']],
      ['添加精彩书签（播放页）', ['B']]
    ] },
    { title: '画面', rows: [
      ['全屏', ['F']],
      ['剧场模式', ['T']],
      ['画中画', ['I']],
      ['倍速减 / 加', ['-', '=']],
      ['隐私模式（模糊封面）', ['Shift', 'B']]
    ] },
    { title: '通用', rows: [
      ['搜索', ['/']],
      ['搜索（任意页面）', ['Ctrl', 'K']],
      ['快捷键面板', ['?']],
      ['关闭 / 取消', ['Esc']]
    ] }
  ];

  function caps(keys) {
    return keys.map(function (k) {
      return k === '…' ? '<em>…</em>' : '<kbd class="kbd">' + ui.esc(k) + '</kbd>';
    }).join('');
  }

  ui.toggleShortcuts = function () {
    if (activeModal && activeModal.kind === 'keys') { closeModal(); return; }
    var html =
      '<div class="modal__panel glass glass--thick" role="document">' +
        '<div class="modal__head">' +
          '<h2 class="modal__title">键盘快捷键</h2>' +
          '<button class="btn btn--icon btn--ghost" type="button" data-act="close" aria-label="关闭">' + DR.icon('close') + '</button>' +
        '</div>' +
        '<div class="keys">' +
          SHORTCUTS.map(function (g) {
            return '<div class="keys__group"><h3>' + ui.esc(g.title) + '</h3>' +
              g.rows.map(function (r) {
                return '<div class="keys__row"><span>' + ui.esc(r[0]) + '</span><span class="keys__caps">' + caps(r[1]) + '</span></div>';
              }).join('') + '</div>';
          }).join('') +
        '</div>' +
      '</div>';
    var m = openModal(html, { kind: 'keys' });
    m.querySelector('[data-act="close"]').addEventListener('click', function () { closeModal(); });
  };

  /* ── 悬浮提示（data-tip / data-key） ─────────────────────── */

  var tipEl = null, tipTimer = 0, tipTarget = null;

  function ensureTip() {
    if (!tipEl) {
      tipEl = document.createElement('div');
      tipEl.className = 'tip glass glass--thin';
      tipEl.setAttribute('role', 'tooltip');
      document.body.appendChild(tipEl);
    }
    return tipEl;
  }

  function showTip(t) {
    if (t.closest && t.closest('.menu.is-open')) return;
    var el = ensureTip();
    var key = t.getAttribute('data-key');
    el.innerHTML = '<span>' + ui.esc(t.getAttribute('data-tip')) + '</span>' +
      (key ? '<kbd class="kbd">' + ui.esc(key) + '</kbd>' : '');
    var r = t.getBoundingClientRect();
    var w = el.offsetWidth, h = el.offsetHeight;
    var x = ui.clamp(r.left + r.width / 2 - w / 2, 8, window.innerWidth - w - 8);
    var y = r.top - h - 8;
    if (y < 8) y = r.bottom + 8;
    el.style.setProperty('--tx', Math.round(x) + 'px');
    el.style.setProperty('--ty', Math.round(y) + 'px');
    el.classList.add('is-on');
  }

  function hideTip() {
    clearTimeout(tipTimer);
    tipTarget = null;
    if (tipEl) tipEl.classList.remove('is-on');
  }

  document.addEventListener('pointerover', function (e) {
    var t = e.target && e.target.closest ? e.target.closest('[data-tip]') : null;
    if (!t) { if (tipTarget) hideTip(); return; }
    if (t === tipTarget) return;
    hideTip();
    tipTarget = t;
    tipTimer = setTimeout(function () { if (tipTarget === t) showTip(t); }, 360);
  });
  document.addEventListener('pointerout', function (e) {
    if (tipTarget && !tipTarget.contains(e.relatedTarget)) hideTip();
  });
  document.addEventListener('pointerdown', hideTip, true);
  window.addEventListener('scroll', hideTip, true);
  window.addEventListener('blur', hideTip);

  /* ── 指针高光：给玻璃和封面写入 --mx / --my ─────────────── */

  var glareTarget = null, glareRect = null;

  document.addEventListener('pointerover', function (e) {
    var t = e.target && e.target.closest ? e.target.closest('.card__cover, .glass--live') : null;
    glareTarget = t;
    glareRect = t ? t.getBoundingClientRect() : null;
  }, { passive: true });

  document.addEventListener('pointermove', function (e) {
    if (!glareTarget) return;
    glareTarget.style.setProperty('--mx', (e.clientX - glareRect.left) + 'px');
    glareTarget.style.setProperty('--my', (e.clientY - glareRect.top) + 'px');
  }, { passive: true });

  /* ── 分段控件 ────────────────────────────────────────────── */

  ui.seg = function (root, onChange) {
    var btns = Array.prototype.slice.call(root.querySelectorAll('.seg__btn'));
    var thumb = root.querySelector('.seg__thumb');

    function place(btn) {
      if (!btn || !thumb) return;
      thumb.style.setProperty('--seg-x', btn.offsetLeft + 'px');
      thumb.style.setProperty('--seg-w', btn.offsetWidth + 'px');
    }

    function select(val, silent) {
      var current = null;
      btns.forEach(function (b) {
        var on = b.dataset.val === val;
        b.setAttribute('aria-selected', on ? 'true' : 'false');
        b.tabIndex = on ? 0 : -1;
        if (on) current = b;
      });
      place(current);
      if (!silent && onChange) onChange(val);
    }

    btns.forEach(function (b) {
      b.addEventListener('click', function () {
        if (b.getAttribute('aria-selected') !== 'true') select(b.dataset.val);
      });
    });

    root.addEventListener('keydown', function (e) {
      var dir = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
      if (!dir) return;
      e.preventDefault();
      var i = btns.findIndex(function (b) { return b.getAttribute('aria-selected') === 'true'; });
      var next = btns[(i + dir + btns.length) % btns.length];
      select(next.dataset.val);
      next.focus();
    });

    if (window.ResizeObserver) {
      new ResizeObserver(function () {
        place(root.querySelector('[aria-selected="true"]'));
      }).observe(root);
    }

    return {
      select: select,
      refresh: function () { place(root.querySelector('[aria-selected="true"]')); }
    };
  };

  /* ── 下拉菜单 ────────────────────────────────────────────── */

  ui.menu = function (root, onPick) {
    var btn = root.querySelector('.menu__btn');
    var pop = root.querySelector('.menu__pop');
    var label = btn.querySelector('.menu__label');

    function setOpen(v) {
      root.classList.toggle('is-open', v);
      btn.setAttribute('aria-expanded', v ? 'true' : 'false');
      if (v) {
        var cur = pop.querySelector('[aria-checked="true"]');
        if (cur) cur.focus();
      }
    }

    function setValue(val, text) {
      Array.prototype.forEach.call(pop.querySelectorAll('.menu__item'), function (it) {
        it.setAttribute('aria-checked', it.dataset.val === val ? 'true' : 'false');
      });
      if (label && text) label.textContent = text;
    }

    btn.addEventListener('click', function (e) {
      e.stopPropagation();
      setOpen(!root.classList.contains('is-open'));
    });

    pop.addEventListener('click', function (e) {
      var it = e.target.closest('.menu__item');
      if (!it) return;
      setValue(it.dataset.val, it.dataset.label || it.textContent.trim());
      setOpen(false);
      if (onPick) onPick(it.dataset.val);
    });

    root.addEventListener('keydown', function (e) {
      var items = Array.prototype.slice.call(pop.querySelectorAll('.menu__item'));
      var i = items.indexOf(document.activeElement);
      if (e.key === 'Escape' && root.classList.contains('is-open')) {
        e.preventDefault();
        e.stopPropagation();
        setOpen(false);
        btn.focus();
      } else if (e.key === 'ArrowDown' && root.classList.contains('is-open')) {
        e.preventDefault();
        items[(i + 1) % items.length].focus();
      } else if (e.key === 'ArrowUp' && root.classList.contains('is-open')) {
        e.preventDefault();
        items[(i - 1 + items.length) % items.length].focus();
      } else if ((e.key === 'Enter' || e.key === ' ') && document.activeElement === btn) {
        e.preventDefault();
        setOpen(!root.classList.contains('is-open'));
      }
    });

    document.addEventListener('click', function (e) {
      if (root.classList.contains('is-open') && !root.contains(e.target)) setOpen(false);
    });

    return {
      setValue: setValue,
      close: function () { setOpen(false); },
      isOpen: function () { return root.classList.contains('is-open'); }
    };
  };
})();
