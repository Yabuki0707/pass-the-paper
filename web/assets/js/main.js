/* ==========================================================================
   拿我纸来 NWZL — 入口
   hash 路由、顶栏、搜索、全局快捷键、视图切换、启动流程
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR, ui = DR.ui, store = DR.store, data = DR.data;

  var route = { view: 'home' };
  var homeScroll = 0;
  var leaveTimers = {};
  var els = {};

  /** 站内跳转：path 形如 '' / 'v/ID' / '?q=xxx' */
  DR.go = function (path) {
    location.hash = '#' + (path.charAt(0) === '/' ? path : '/' + path);
  };

  function decode(s) {
    try { return decodeURIComponent(s); } catch (e) { return s; }
  }

  function parseHash() {
    var h = location.hash.replace(/^#/, '') || '/';
    var qi = h.indexOf('?');
    var path = qi >= 0 ? h.slice(0, qi) : h;
    var qs = qi >= 0 ? h.slice(qi + 1) : '';
    var p = new URLSearchParams(qs);

    if (path.indexOf('/v/') === 0) {
      return { view: 'player', id: decode(path.slice(3)), restart: p.get('restart') === '1' };
    }
    return {
      view: 'home',
      state: {
        view: p.get('view') || store.getPref('view') || 'all',
        src: p.get('src') || store.getPref('src') || 'all',
        q: p.get('q') || '',
        sort: p.get('sort') || store.getPref('sort') || 'default'
      }
    };
  }

  function switchView(name) {
    var next = document.getElementById('view-' + name);
    var prev = document.getElementById('view-' + (name === 'home' ? 'player' : 'home'));
    if (document.body.dataset.view === name) return;
    document.body.dataset.view = name;

    next.classList.remove('is-leaving');
    next.classList.add('is-active');
    prev.classList.remove('is-active');
    prev.classList.add('is-leaving');

    clearTimeout(leaveTimers[prev.id]);
    leaveTimers[prev.id] = setTimeout(function () { prev.classList.remove('is-leaving'); }, 720);
  }

  function onRoute() {
    var r = parseHash();
    if (r.view === 'player') {
      if (route.view === 'home') homeScroll = window.scrollY;
      DR.home.leave();
      switchView('player');
      DR.player.open(r.id, { restart: r.restart });
    } else {
      DR.player.close();
      switchView('home');
      document.title = (data.libraryName || '拿我纸来') + ' · 本地视频库';
      DR.home.setState(r.state, true);
      DR.home.syncUrl();
      DR.home.enter();
      window.scrollTo(0, homeScroll);
    }
    route = r;
  }

  /* ── 顶栏 ────────────────────────────────────────────────── */

  function focusSearch() {
    if (route.view !== 'home') DR.go('');
    setTimeout(function () {
      els.search.focus();
      els.search.select();
    }, 60);
  }

  function applyBlur(on) {
    document.body.classList.toggle('is-blur', !!on);
    var btn = els.btnBlur;
    btn.setAttribute('aria-pressed', on ? 'true' : 'false');
    btn.innerHTML = DR.icon(on ? 'eye-off' : 'eye');
    btn.setAttribute('data-tip', on ? '关闭隐私模式' : '隐私模式：模糊封面与暂停画面');
  }

  function toggleBlur() {
    var on = !store.getPref('blur');
    store.setPref('blur', on);
    ui.toast(on ? '隐私模式已开启' : '隐私模式已关闭', { icon: on ? 'eye-off' : 'eye' });
  }

  function randomPlay() {
    var v = data.random([DR.player.currentId()]);
    if (v) DR.go('v/' + encodeURIComponent(v.id));
  }

  function syncSearchUI() {
    var has = !!els.search.value;
    els.searchWrap.classList.toggle('has-value', has);
    els.searchClear.hidden = !has;
  }

  function applySearch() {
    var q = els.search.value.trim();
    syncSearchUI();
    if (route.view !== 'home') { DR.go('?q=' + encodeURIComponent(q)); return; }
    DR.home.setState({ q: q });
  }

  function bindTopbar() {
    var debounced = ui.debounce(applySearch, 140);

    els.search.addEventListener('input', debounced);
    els.search.addEventListener('keydown', function (e) {
      if (e.key === 'Enter') {
        e.preventDefault();
        applySearch();
        var first = document.querySelector('#home-body .card__title a, #home-body .hrow__title');
        if (first) location.hash = first.getAttribute('href');
        else els.search.blur();
      } else if (e.key === 'Escape') {
        if (els.search.value) { els.search.value = ''; applySearch(); }
        else els.search.blur();
      } else if (e.key === 'ArrowDown') {
        e.preventDefault();
        var first = document.querySelector('#home-body .card__title a, #home-body .hrow__title');
        if (first) first.focus();
      }
    });

    els.searchClear.addEventListener('click', function () {
      els.search.value = '';
      applySearch();
      els.search.focus();
    });

    els.btnRandom.addEventListener('click', randomPlay);
    els.btnBlur.addEventListener('click', toggleBlur);
    els.btnKeys.addEventListener('click', function () { ui.toggleShortcuts(); });

    window.addEventListener('scroll', function () {
      els.topbar.classList.toggle('is-scrolled', window.scrollY > 6);
    }, { passive: true });
  }

  /* ── 全局快捷键 ──────────────────────────────────────────── */

  function onKeyDown(e) {
    if (ui.modalOpen()) return;

    var t = e.target;
    var tag = t && t.tagName;

    if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
      e.preventDefault();
      focusSearch();
      return;
    }
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || (t && t.isContentEditable)) return;
    if (e.ctrlKey || e.metaKey || e.altKey) return;

    switch (e.key) {
      case '/': e.preventDefault(); focusSearch(); return;
      case '?': e.preventDefault(); ui.toggleShortcuts(); return;
      case 'b': case 'B': toggleBlur(); return;
      case 'r': case 'R': if (data.loaded) randomPlay(); return;
    }

    if (route.view !== 'player') return;
    // 焦点在按钮 / 链接上时，空格交给按钮自己处理
    if (e.key === ' ' && (tag === 'BUTTON' || tag === 'A')) return;
    if (DR.player.key(e)) e.preventDefault();
  }

  /* ── 启动 ────────────────────────────────────────────────── */

  function showFatal() {
    document.getElementById('view-home').innerHTML =
      '<div class="page"><div class="state state--error glass" style="margin-top:48px">' +
        '<div class="state__icon">' + DR.icon('alert', 'ic--lg') + '</div>' +
        '<h2 class="state__title">需要通过本地服务打开</h2>' +
        '<p class="state__text">浏览器不允许直接用 <code>file://</code> 读取视频清单和播放进度。<br>' +
          '请运行 <code>nwzl serve</code> 启动本地服务后再通过浏览器访问。</p>' +
      '</div></div>';
  }

  function applyBranding() {
    var cn = data.libraryName || '拿我纸来';
    var en = data.librarySubtitle || 'NWZL';
    document.title = cn + ' · 本地视频库';
    var brand = document.querySelector('.brand');
    if (brand) brand.setAttribute('aria-label', cn + ' 首页');
    var cnEl = document.querySelector('.brand__cn');
    if (cnEl) cnEl.textContent = cn;
    var enEl = document.querySelector('.brand__en');
    if (enEl) enEl.textContent = en;
    var footBrand = document.getElementById('foot-brand');
    if (footBrand) footBrand.textContent = en ? (cn + ' ' + en) : cn;
  }

  function boot() {
    DR.mountIcons();

    if (location.protocol === 'file:') { showFatal(); return; }

    els.topbar = document.getElementById('topbar');
    els.search = document.getElementById('search');
    els.searchWrap = els.search.closest('.search');
    els.searchClear = document.getElementById('search-clear');
    els.btnRandom = document.getElementById('btn-random');
    els.btnBlur = document.getElementById('btn-blur');
    els.btnKeys = document.getElementById('btn-keys');

    DR.home.mount();
    bindTopbar();
    applyBlur(store.getPref('blur'));
    store.on('pref', function (e) { if (e && e.key === 'blur') applyBlur(e.value); });
    syncSearchUI();

    document.addEventListener('keydown', onKeyDown);
    window.addEventListener('pagehide', function () { DR.player.flush(); });
    document.addEventListener('visibilitychange', function () {
      if (document.visibilityState === 'hidden') DR.player.flush();
    });

    data.load().then(function () {
      var valid = {};
      data.videos.forEach(function (v) { valid[v.id] = true; });
      store.prune(valid);

      applyBranding();
      DR.home.ready();
      window.addEventListener('hashchange', onRoute);
      onRoute();

      if (!store.getPref('seenKeys')) {
        setTimeout(function () {
          ui.toast('按 ? 查看全部键盘快捷键', { icon: 'keyboard', duration: 5200 });
          store.setPref('seenKeys', true);
        }, 1400);
      }
    }).catch(function (err) {
      console.error('[NWZL] 读取清单失败：', err);
      DR.home.showError(err);
    });
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
  else boot();
})();
