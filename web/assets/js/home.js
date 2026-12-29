/* ==========================================================================
   拿我纸来 NWZL — 首页
   筛选栏、聚光位、继续观看货架、视频网格、观看历史，以及所有空/错/加载状态
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR, ui = DR.ui, store = DR.store, data = DR.data;
  var home = DR.home = {};

  var state = { view: 'all', src: 'all', q: '', sort: 'default', unseen: false, hd4k: false, hevc: false, tag: '' };
  var els = {};
  var seg = null, sortMenu = null;
  var scrub = { card: null, v: null, timer: 0, x: 0 };

  home.state = function () { return state; };
  home.cardHTML = cardHTML;

  /* ── 挂载 ────────────────────────────────────────────────── */

  home.mount = function () {
    els.body = document.getElementById('home-body');
    els.viewSeg = document.getElementById('view-seg');
    els.chips = document.getElementById('src-chips');
    els.extraChips = document.getElementById('extra-chips');
    els.sortMenu = document.getElementById('sort-menu');
    els.sortHome = els.sortMenu.parentNode;
    els.clear = document.getElementById('btn-clear');
    els.nFav = document.getElementById('n-fav');
    els.nHistory = document.getElementById('n-history');
    els.search = document.getElementById('search');
    els.searchWrap = els.search.closest('.search');
    els.searchClear = document.getElementById('search-clear');

    els.sortMenu.querySelector('.menu__pop').innerHTML = data.SORTS.map(function (s) {
      return '<button class="menu__item" type="button" role="option" data-val="' + ui.esc(s.val) + '" data-label="' + ui.esc(s.label) + '" aria-checked="false">' +
        '<span>' + ui.esc(s.label) + '</span>' + DR.icon('check') + '</button>';
    }).join('');

    seg = ui.seg(els.viewSeg, function (val) { setState({ view: val }); });
    sortMenu = ui.menu(els.sortMenu, function (val) { setState({ sort: val }); });

    els.chips.addEventListener('click', function (e) {
      var c = e.target.closest('.chip');
      if (c) setState({ src: c.dataset.src });
    });

    if (els.extraChips) {
      els.extraChips.addEventListener('click', function (e) {
        var c = e.target.closest('.chip');
        if (!c) return;
        if (c.dataset.filter === 'unseen') setState({ unseen: !state.unseen });
        else if (c.dataset.filter === 'hd4k') setState({ hd4k: !state.hd4k });
        else if (c.dataset.filter === 'hevc') setState({ hevc: !state.hevc });
        else if (c.dataset.tag) setState({ tag: state.tag === c.dataset.tag ? '' : c.dataset.tag });
      });
    }

    els.clear.addEventListener('click', function () {
      setState({ q: '', src: 'all', unseen: false, hd4k: false, hevc: false, tag: '' });
    });

    bindBody();
    renderSkeleton();
  };

  /** 清单加载完成后调用 */
  home.ready = function () {
    var total = data.videos.length;
    var html = '<span class="filters__label">来源</span>' +
      '<button class="chip" type="button" data-src="all" aria-pressed="true">全部<span class="chip__n">' + total + '</span></button>';
    data.sources.forEach(function (s) {
      html += '<button class="chip" type="button" data-src="' + ui.esc(s.id) + '" aria-pressed="false">' +
        '<i class="dot" style="--c:' + s.color + '"></i>' + ui.esc(s.name) +
        '<span class="chip__n">' + s.count + '</span></button>';
    });
    els.chips.innerHTML = html;
    renderExtraChips();
  };

  function hasExtraFilter() {
    return !!(state.unseen || state.hd4k || state.hevc || state.tag);
  }

  function renderExtraChips() {
    if (!els.extraChips || !data.loaded) return;
    var unseenCount = 0, count4k = 0, countHevc = 0;
    data.videos.forEach(function (v) {
      var p = store.getProgress(v.id);
      if (!(p && p.done)) unseenCount++;
      if (v.is4k) count4k++;
      if (v.isHevc) countHevc++;
    });
    var tags = data.availableTags ? data.availableTags() : [];
    var parts = [];
    if (unseenCount > 0) {
      parts.push('<button class="chip" type="button" data-filter="unseen" aria-pressed="' + (state.unseen ? 'true' : 'false') + '">未看<span class="chip__n">' + unseenCount + '</span></button>');
    }
    if (count4k > 0) {
      parts.push('<button class="chip" type="button" data-filter="hd4k" aria-pressed="' + (state.hd4k ? 'true' : 'false') + '">4K<span class="chip__n">' + count4k + '</span></button>');
    }
    if (countHevc > 0) {
      parts.push('<button class="chip" type="button" data-filter="hevc" aria-pressed="' + (state.hevc ? 'true' : 'false') + '">HEVC<span class="chip__n">' + countHevc + '</span></button>');
    }
    tags.forEach(function (item) {
      var on = state.tag === item.tag;
      parts.push('<button class="chip chip--tag" type="button" data-tag="' + ui.esc(item.tag) + '" aria-pressed="' + (on ? 'true' : 'false') + '">' +
        '#' + ui.esc(item.tag) + '<span class="chip__n">' + item.count + '</span></button>');
    });
    if (!parts.length) {
      els.extraChips.innerHTML = '';
      els.extraChips.hidden = true;
      return;
    }
    els.extraChips.innerHTML = '<span class="filters__label">筛选</span>' + parts.join('');
    els.extraChips.hidden = false;
  }

  /* ── 状态 ────────────────────────────────────────────────── */

  function setState(patch, fromRoute) {
    Object.assign(state, patch);
    if (state.view !== 'fav' && state.view !== 'history') state.view = 'all';
    if (state.src !== 'all' && !data.sourceById(state.src)) state.src = 'all';
    if (!data.CMP[state.sort] || state.view !== 'all') state.sort = 'default';
    state.unseen = !!state.unseen;
    state.hd4k = !!state.hd4k;
    state.hevc = !!state.hevc;
    state.tag = state.tag ? String(state.tag) : '';
    state.q = String(state.q || '');

    store.setPref('view', state.view);
    store.setPref('src', state.src);
    store.setPref('sort', state.sort);

    syncControls();
    render();
    if (!fromRoute) syncUrl();
  }

  home.setState = setState;

  function syncUrl() {
    var p = new URLSearchParams();
    if (state.view !== 'all') p.set('view', state.view);
    if (state.src !== 'all') p.set('src', state.src);
    if (state.q) p.set('q', state.q);
    if (state.sort !== 'default') p.set('sort', state.sort);
    if (state.unseen) p.set('unseen', '1');
    if (state.hd4k) p.set('q4k', '1');
    if (state.hevc) p.set('hevc', '1');
    if (state.tag) p.set('tag', state.tag);
    var qs = p.toString();
    var hash = '#/' + (qs ? '?' + qs : '');
    if (location.hash !== hash) history.replaceState(null, '', hash);
  }

  home.syncUrl = syncUrl;

  function syncControls() {
    seg.select(state.view, true);
    Array.prototype.forEach.call(els.chips.querySelectorAll('.chip'), function (c) {
      c.setAttribute('aria-pressed', c.dataset.src === state.src ? 'true' : 'false');
    });
    renderExtraChips();
    var sortDef = data.SORTS.filter(function (s) { return s.val === state.sort; })[0] || data.SORTS[0];
    sortMenu.setValue(state.sort, sortDef.label);
    var fixed = state.view !== 'all';
    els.sortMenu.querySelector('.menu__btn').disabled = fixed;
    els.clear.hidden = !(state.q || state.src !== 'all' || hasExtraFilter());
    if (document.activeElement !== els.search && els.search.value !== state.q) els.search.value = state.q;
    els.searchWrap.classList.toggle('has-value', !!state.q);
    els.searchClear.hidden = !state.q;
  }

  function updateCounts() {
    var st = store.stats();
    els.nFav.textContent = st.favorites;
    els.nHistory.textContent = st.history;
    var foot = document.getElementById('foot-stat');
    if (foot && data.loaded) {
      foot.textContent = data.videos.length + ' 个视频 · ' + ui.fmtLong(data.sumDuration(data.videos));
    }
  }

  /* ── 渲染 ────────────────────────────────────────────────── */

  function render() {
    if (!data.loaded) { renderSkeleton(); return; }
    updateCounts();
    var list = data.select(state);
    var html;
    if (state.view === 'history') {
      html = renderHistory(list);
    } else {
      html = '';
      if (state.view === 'all' && !state.q && !hasExtraFilter()) {
        if (state.src === 'all') html += renderHero();
        html += renderShelf();
      }
      html += renderSection(list);
    }
    clearScrub();
    els.body.innerHTML = html;
    // 排序菜单挂到列表标题行右侧；收藏 / 历史里排序不生效，收回并隐藏
    var tools = document.getElementById('sec-tools');
    if (tools && state.view === 'all') tools.appendChild(els.sortMenu);
    else if (els.sortHome) els.sortHome.appendChild(els.sortMenu);
  }

  home.enter = function () {
    // 视图从隐藏变为可见后，分段控件的滑块需要重新量一次位置
    if (seg) seg.refresh();
  };

  home.leave = function () { clearScrub(); };

  function renderSkeleton() {
    var one = '<div class="card"><div class="skel skel--cover"></div>' +
      '<div class="card__body"><div class="skel skel--line w70"></div><div class="skel skel--line w40"></div></div></div>';
    els.body.innerHTML =
      '<div class="sec"><div class="sec-head"><div><div class="skel skel--line" style="width:170px;height:22px"></div></div></div>' +
      '<div class="grid">' + new Array(12).join(one) + one + '</div></div>';
  }

  home.showError = function (err) {
    els.body.innerHTML =
      '<div class="state state--error glass">' +
        '<div class="state__icon">' + DR.icon('alert', 'ic--lg') + '</div>' +
        '<h2 class="state__title">无法读取视频清单</h2>' +
        '<p class="state__text">请确认是通过 <code>nwzl serve</code> 启动的（需要本地 http 服务）。' +
          '如果刚新增了视频，运行一次 <code>nwzl manifest build</code> 再刷新。' +
          (err && err.message ? '<br>错误信息：' + ui.esc(err.message) : '') + '</p>' +
        '<div class="state__actions"><button class="btn btn--primary" type="button" data-act="reload">' + DR.icon('refresh') + '重试</button></div>' +
      '</div>';
  };

  function progressOf(v) {
    var p = store.getProgress(v.id);
    if (!p || !p.d) return { p: null, pct: 0, done: false };
    return { p: p, pct: Math.min(100, (p.t / p.d) * 100), done: !!p.done };
  }

  /* ── 聚光位 ──────────────────────────────────────────────── */

  function pickHero() {
    var resumed = store.inProgress()
      .map(function (x) { return data.byId[x.id]; })
      .filter(function (v) { return v && v.ok; });
    if (resumed.length) return { v: resumed[0], mode: 'resume' };
    var newest = data.videos
      .filter(function (v) { return v.ok; })
      .sort(function (a, b) { return b.mtime - a.mtime; })[0];
    return newest ? { v: newest, mode: 'new' } : null;
  }

  function renderHero() {
    var h = pickHero();
    if (!h) return '';
    var v = h.v;
    var pr = progressOf(v);
    var fav = store.isFav(v.id);

    var vidHref = '#/v/' + ui.esc(encodeURIComponent(v.id));
    var vidId = ui.esc(v.id);
    var heroPosterBg = ui.safeCssUrl(v.poster);
    var heroPosterImg = ui.safeUrl(v.poster);
    var warnBadge = v.browserCompatible === false
      ? '<i></i><span class="is-warn" title="此视频编码在部分浏览器可能无法直接播放">' +
        ui.esc((v.vcodec ? v.vcodec.toUpperCase() + ' · ' : '') + '兼容性提示') + '</span>'
      : '';

    return '<section class="hero glass glass--live" aria-label="聚光">' +
      (heroPosterBg ? '<div class="hero__bg" style="background-image:url(' + ui.esc(heroPosterBg) + ')"></div>' : '') +
      '<div class="hero__shade"></div>' +
      '<div class="hero__text">' +
        '<span class="hero__kicker">' + (h.mode === 'resume' ? '继续观看' : '最近添加') + '</span>' +
        '<h1 class="hero__title">' + ui.esc(v.title) + '</h1>' +
        '<div class="hero__meta">' +
          '<span class="src"><i class="dot" style="--c:' + v.srcColor + '"></i>' + ui.esc(v.srcName) + '</span><i></i>' +
          '<span class="num">' + ui.fmtTime(v.duration) + '</span><i></i>' +
          (v.width ? '<span class="num">' + ui.fmtQuality(v.width, v.height) + '</span><i></i>' : '') +
          '<span class="num">' + ui.fmtSize(v.size) + '</span><i></i>' +
          '<span>' + ui.fmtDate(v.mtime) + '</span>' +
          warnBadge +
        '</div>' +
        (pr.p ? '<div class="hero__progress"><div class="hero__track"><i style="--p:' + pr.pct.toFixed(1) + '%"></i></div>' +
          '<span>已看 <b>' + Math.round(pr.pct) + '%</b> · 剩余 <b>' + ui.fmtTime(Math.max(0, v.duration - pr.p.t)) + '</b></span></div>' : '') +
        '<div class="hero__actions">' +
          '<a class="btn btn--primary btn--lg" href="' + vidHref + '">' + DR.icon('play') + (pr.p ? '继续播放' : '立即播放') + '</a>' +
          (pr.p ? '<a class="btn btn--ghost btn--lg" href="' + vidHref + '?restart=1">' + DR.icon('replay') + '从头播放</a>' : '') +
          '<button class="btn btn--icon" type="button" data-act="fav" data-id="' + vidId + '" aria-pressed="' + (fav ? 'true' : 'false') + '" aria-label="收藏" data-tip="收藏">' + DR.icon('heart') + '</button>' +
        '</div>' +
      '</div>' +
      '<a class="hero__poster" href="' + vidHref + '" aria-label="播放 ' + ui.esc(v.title) + '">' +
        (heroPosterImg ? '<img src="' + ui.esc(heroPosterImg) + '" alt="" decoding="async">' : '<span class="card__ph">' + DR.icon('film') + '</span>') +
        '<span class="card__veil"></span><span class="card__play">' + DR.icon('play') + '</span>' +
      '</a>' +
    '</section>';
  }

  /* ── 继续观看货架 ────────────────────────────────────────── */

  function renderShelf() {
    var items = store.inProgress()
      .map(function (x) { var v = data.byId[x.id]; return v && v.ok ? v : null; })
      .filter(function (v) { return v && (state.src === 'all' || v.src === state.src); })
      .slice(0, 14);
    if (!items.length) return '';

    return '<section class="shelf" aria-label="继续观看">' +
      '<div class="shelf__head">' +
        '<div><h2 class="shelf__title">继续观看</h2><p class="shelf__sub"><b>' + items.length + '</b> 个视频看到一半</p></div>' +
        '<div class="shelf__nav">' +
          '<button class="btn btn--icon btn--sm btn--ghost" type="button" data-act="shelf-prev" aria-label="向左滚动">' + DR.icon('chevron-left') + '</button>' +
          '<button class="btn btn--icon btn--sm btn--ghost" type="button" data-act="shelf-next" aria-label="向右滚动">' + DR.icon('chevron-right') + '</button>' +
        '</div>' +
      '</div>' +
      '<div class="shelf__track" id="shelf-track">' +
        items.map(function (v, i) { return cardHTML(v, i, { shelf: true }); }).join('') +
      '</div>' +
    '</section>';
  }

  /* ── 网格 ────────────────────────────────────────────────── */

  function renderSection(list) {
    var title, sub;
    var st = store.stats();
    var total = ui.fmtLong(data.sumDuration(list));

    if (state.q) {
      title = '搜索结果';
      sub = '“' + ui.esc(state.q) + '” · <b>' + list.length + '</b> 个视频';
    } else if (state.view === 'fav') {
      title = '我的收藏';
      sub = '<b>' + list.length + '</b> 个视频 · 按收藏时间排列';
    } else if (state.src !== 'all') {
      var s = data.sourceById(state.src);
      title = ui.esc(s.name);
      sub = '<b>' + list.length + '</b> 个视频 · 总时长 <b>' + total + '</b>';
    } else {
      title = '全部视频';
      sub = '<b>' + list.length + '</b> 个视频 · 总时长 <b>' + total + '</b> · 已看完 <b>' + st.done + '</b>';
    }

    var head = '<section class="sec"><div class="sec-head"><div>' +
      '<h2 class="sec-head__title">' + title + '</h2><p class="sec-head__sub">' + sub + '</p></div>' +
      '<div class="sec-head__tools" id="sec-tools"></div></div>';

    if (!list.length) return head + emptyState() + '</section>';

    return head + '<div class="grid" id="grid">' +
      list.map(function (v, i) { return cardHTML(v, i, { q: state.q }); }).join('') +
      '</div></section>';
  }

  function emptyState() {
    var icon, title, text, action;
    if (state.q) {
      icon = 'search'; title = '没有找到匹配的视频';
      text = '换个关键词试试，或者清除筛选条件。';
      action = '<button class="btn btn--primary" type="button" data-act="reset">清除筛选</button>';
    } else if (state.view === 'fav') {
      icon = 'heart'; title = '还没有收藏';
      text = '在卡片右上角点一下心形，或在播放页按 <kbd class="kbd">S</kbd>，视频就会出现在这里。';
      action = '<button class="btn btn--primary" type="button" data-act="go-all">看看全部视频</button>';
    } else {
      icon = 'film'; title = '这里还没有视频';
      text = '把视频放进来源文件夹后，运行 <code>nwzl manifest build</code> 即可。';
      action = '<button class="btn btn--primary" type="button" data-act="reset">清除筛选</button>';
    }
    return '<div class="state glass"><div class="state__icon">' + DR.icon(icon, 'ic--lg') + '</div>' +
      '<h3 class="state__title">' + title + '</h3><p class="state__text">' + text + '</p>' +
      '<div class="state__actions">' + action + '</div></div>';
  }

  /* ── 视频卡片（首页与播放页共用） ────────────────────────── */

  function cardHTML(v, i, opts) {
    opts = opts || {};
    var pr = progressOf(v);
    var fav = store.isFav(v.id);
    var cls = 'card' + (pr.done ? ' is-done' : '') + (v.ok ? '' : ' is-broken');

    var meta;
    if (opts.shelf && pr.p) {
      meta = '<span class="is-brand num">剩余 ' + ui.fmtTime(Math.max(0, v.duration - pr.p.t)) + '</span><i></i>' +
        '<span class="num">' + ui.fmtSize(v.size) + '</span>';
    } else {
      meta = '<span class="num">' + ui.fmtSize(v.size) + '</span><i></i><span class="num">' + ui.fmtDate(v.mtime) + '</span>';
      if (pr.done) meta += '<i></i><span class="is-accent">已看完</span>';
      else if (pr.pct > 0) meta += '<i></i><span class="is-brand">已看 ' + Math.round(pr.pct) + '%</span>';
    }

    var vidHref = '#/v/' + ui.esc(encodeURIComponent(v.id));
    var vidId = ui.esc(v.id);
    var posterUrl = ui.safeUrl(v.poster);
    if (v.browserCompatible === false) {
      meta += '<i></i><span class="is-warn" title="此视频编码在部分浏览器可能无法直接播放">' +
        ui.esc((v.vcodec ? v.vcodec.toUpperCase() + ' · ' : '') + '兼容性提示') + '</span>';
    }

    return '<article class="' + cls + '" data-id="' + vidId + '" style="--i:' + Math.min(i, 16) + '">' +
      '<a class="card__cover" href="' + vidHref + '" aria-label="' + ui.esc(v.title) + '">' +
        '<span class="card__ph">' + DR.icon('film') + '</span>' +
        (posterUrl ? '<img class="card__img" src="' + ui.esc(posterUrl) + '" alt="" loading="lazy" decoding="async">' : '') +
        (v.sprite ? '<span class="card__shot"></span>' : '') +
        '<span class="card__veil"></span>' +
        '<span class="card__src"><i class="dot" style="--c:' + v.srcColor + '"></i>' + ui.esc(v.srcName) + '</span>' +
        (v.ok
          ? '<span class="card__dur">' + (pr.done ? DR.icon('check') : '') + ui.fmtTime(v.duration) + '</span>'
          : '<span class="card__dur card__dur--bad">无法读取</span>') +
        '<span class="card__play">' + DR.icon('play') + '</span>' +
        (v.sprite ? '<span class="card__scrub"></span>' : '') +
        (pr.pct > 0 ? '<span class="card__bar"><i style="--p:' + pr.pct.toFixed(1) + '%"></i></span>' : '') +
      '</a>' +
      '<div class="card__body">' +
        '<h3 class="card__title"><a href="' + vidHref + '">' + ui.highlight(v.title, opts.q) + '</a></h3>' +
        '<div class="card__meta">' + meta + '</div>' +
      '</div>' +
      '<button class="card__fav' + (fav ? ' is-on' : '') + '" type="button" data-act="fav" data-id="' + vidId + '" aria-pressed="' + (fav ? 'true' : 'false') + '" aria-label="收藏" data-tip="收藏">' + DR.icon('heart') + '</button>' +
    '</article>';
  }

  /* ── 观看历史 ────────────────────────────────────────────── */

  function renderHistory(list) {
    var head = '<section class="sec"><div class="sec-head"><div>' +
      '<h2 class="sec-head__title">观看历史</h2>' +
      '<p class="sec-head__sub"><b>' + list.length + '</b> 条记录 · 只保存在这台电脑的这个浏览器里</p></div>' +
      (list.length ? '<button class="btn btn--sm btn--ghost" type="button" data-act="clear-history">' + DR.icon('trash', 'ic--sm') + '清空历史</button>' : '') +
      '</div>';

    if (!list.length) {
      return head + '<div class="state glass"><div class="state__icon">' + DR.icon('history', 'ic--lg') + '</div>' +
        '<h3 class="state__title">还没有观看记录</h3><p class="state__text">打开任意一个视频，这里就会记下你看到哪里。</p>' +
        '<div class="state__actions"><button class="btn btn--primary" type="button" data-act="go-all">看看全部视频</button></div></div></section>';
    }

    var hmap = {};
    store.history().forEach(function (h) { hmap[h.id] = h; });

    var groups = [], cur = null;
    list.forEach(function (v, i) {
      var h = hmap[v.id] || { at: 0, t: 0 };
      var label = ui.dayLabel(h.at);
      if (!cur || cur.label !== label) { cur = { label: label, rows: [] }; groups.push(cur); }
      cur.rows.push({ v: v, h: h, i: i });
    });

    return head + '<div class="hlist">' + groups.map(function (g) {
      return '<h3 class="hlist__day">' + ui.esc(g.label) + '</h3>' + g.rows.map(rowHTML).join('');
    }).join('') + '</div></section>';
  }

  function rowHTML(r) {
    var v = r.v, h = r.h;
    var pr = progressOf(v);
    var status = '';
    if (pr.done) status = '<span class="is-accent">已看完</span>';
    else if (pr.p) status = '<span class="is-brand num">看到 ' + ui.fmtTime(pr.p.t) + ' / ' + ui.fmtTime(pr.p.d) + '</span>';

    var vidHref = '#/v/' + ui.esc(encodeURIComponent(v.id));
    var vidId = ui.esc(v.id);
    var posterUrl = ui.safeUrl(v.poster);

    return '<div class="hrow" data-id="' + vidId + '" style="--i:' + Math.min(r.i, 16) + '">' +
      '<a class="hrow__cover" href="' + vidHref + '" tabindex="-1" aria-hidden="true">' +
        (posterUrl ? '<img src="' + ui.esc(posterUrl) + '" alt="" loading="lazy" decoding="async">' : '') +
        (v.ok ? '<span class="plist__dur">' + ui.fmtTime(v.duration) + '</span>' : '<span class="plist__dur">无法读取</span>') +
        (pr.pct > 0 ? '<span class="card__bar"><i style="--p:' + pr.pct.toFixed(1) + '%"></i></span>' : '') +
      '</a>' +
      '<div class="hrow__main">' +
        '<a class="hrow__title" href="' + vidHref + '">' + ui.esc(v.title) + '</a>' +
        '<div class="hrow__meta">' +
          '<span class="src"><i class="dot" style="--c:' + v.srcColor + '"></i>' + ui.esc(v.srcName) + '</span>' +
          '<span>' + ui.fmtAgo(h.at) + '</span>' + status +
        '</div>' +
      '</div>' +
      '<button class="hrow__remove" type="button" data-act="rm-history" data-id="' + vidId + '" aria-label="从历史中移除" data-tip="移除">' + DR.icon('close') + '</button>' +
    '</div>';
  }

  /* ── 事件 ────────────────────────────────────────────────── */

  function bindBody() {
    els.body.addEventListener('click', function (e) {
      var t = e.target.closest('[data-act]');
      if (!t) return;
      var act = t.dataset.act, id = t.dataset.id;
      if (act === 'fav') toggleFav(t, id);
      else if (act === 'reset') setState({ q: '', src: 'all', unseen: false, hd4k: false, hevc: false, tag: '' });
      else if (act === 'go-all') setState({ view: 'all', src: 'all', q: '', unseen: false, hd4k: false, hevc: false, tag: '' });
      else if (act === 'shelf-prev') shelfScroll(-1);
      else if (act === 'shelf-next') shelfScroll(1);
      else if (act === 'rm-history') { store.removeHistory(id); render(); }
      else if (act === 'clear-history') confirmClearHistory();
      else if (act === 'reload') location.reload();
    });

    // 封面加载失败 → 退回到占位
    els.body.addEventListener('error', function (e) {
      if (e.target && e.target.tagName === 'IMG') {
        var c = e.target.closest('.card');
        if (c) c.classList.add('is-broken');
      }
    }, true);

    // 悬停封面：稍等片刻后开始“拖动预览”
    els.body.addEventListener('pointerover', onOver);
    els.body.addEventListener('pointerout', onOut);
    els.body.addEventListener('pointermove', onMove);

    // 聚光位封面的轻微 3D 倾斜
    els.body.addEventListener('pointermove', function (e) {
      var p = e.target.closest ? e.target.closest('.hero__poster') : null;
      if (!p) return;
      var r = p.getBoundingClientRect();
      var x = (e.clientX - r.left) / r.width - 0.5;
      var y = (e.clientY - r.top) / r.height - 0.5;
      p.style.setProperty('--ry', (-x * 7).toFixed(2));
      p.style.setProperty('--rx', (y * 5).toFixed(2));
    });
    els.body.addEventListener('pointerout', function (e) {
      var p = e.target.closest ? e.target.closest('.hero__poster') : null;
      if (p && !p.contains(e.relatedTarget)) {
        p.style.setProperty('--ry', '0');
        p.style.setProperty('--rx', '0');
      }
    });
  }

  function toggleFav(btn, id) {
    var on = store.toggleFav(id);
    btn.classList.toggle('is-on', on);
    btn.setAttribute('aria-pressed', on ? 'true' : 'false');
    btn.classList.remove('is-pop');
    void btn.offsetWidth;
    btn.classList.add('is-pop');
    ui.toast(on ? '已加入收藏' : '已取消收藏', { icon: 'heart' });
    updateCounts();
    if (state.view === 'fav') render();
  }

  function shelfScroll(dir) {
    var tr = document.getElementById('shelf-track');
    if (!tr) return;
    tr.scrollBy({ left: dir * Math.max(300, tr.clientWidth * 0.8), behavior: 'smooth' });
  }

  function confirmClearHistory() {
    ui.confirm({
      title: '清空观看历史？',
      text: '历史记录会被清空，播放进度和收藏不受影响。',
      confirmText: '清空',
      danger: true
    }).then(function (ok) {
      if (!ok) return;
      store.clearHistory();
      render();
      ui.toast('观看历史已清空', { icon: 'trash' });
    });
  }

  /* 悬停预览 */
  function onOver(e) {
    var cover = e.target.closest ? e.target.closest('.card__cover') : null;
    if (!cover) return;
    var card = cover.closest('.card');
    if (!card || scrub.card === card) return;
    clearScrub();
    var v = data.byId[card.dataset.id];
    if (!v || !v.sprite || !v.ok) return;
    scrub.card = card;
    scrub.v = v;
    scrub.timer = setTimeout(startScrub, 360);
  }

  function startScrub() {
    var card = scrub.card, v = scrub.v;
    if (!card || !v) return;
    var img = new Image();
    img.onload = function () {
      if (scrub.card !== card) return;
      card.classList.add('is-scrub');
      paintScrub();
    };
    img.onerror = function () { clearScrub(); };
    img.src = v.sprite;
  }

  function paintScrub() {
    var card = scrub.card, v = scrub.v;
    if (!card || !v || !card.classList.contains('is-scrub')) return;
    var cover = card.querySelector('.card__cover');
    var r = cover.getBoundingClientRect();
    var f = ui.clamp((scrub.x - r.left) / r.width, 0, 0.9999);
    ui.spriteFrame(cover.querySelector('.card__shot'), v, ui.frameAt(v, f));
    cover.querySelector('.card__scrub').textContent = ui.fmtTime(v.duration * f);
  }

  function onMove(e) {
    scrub.x = e.clientX;
    if (!scrub.card) return;
    var cover = scrub.card.querySelector('.card__cover');
    if (cover && cover.contains(e.target)) paintScrub();
  }

  function onOut(e) {
    if (!scrub.card) return;
    var cover = scrub.card.querySelector('.card__cover');
    if (!cover.contains(e.relatedTarget)) clearScrub();
  }

  function clearScrub() {
    clearTimeout(scrub.timer);
    if (scrub.card) scrub.card.classList.remove('is-scrub');
    scrub.card = null;
    scrub.v = null;
  }
})();
