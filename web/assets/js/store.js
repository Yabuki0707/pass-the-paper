/* ==========================================================================
   拿我纸来 NWZL — 状态存储
   播放进度 / 收藏 / 观看历史 / 偏好，全部放在浏览器 localStorage。
   读写都做了容错：隐私模式或存储已满时退回内存，不会让页面崩掉。
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR = window.DR || {};
  var NS = 'dr.v1.';
  var MEM = {};            // localStorage 不可用时的内存兜底
  var persistent = true;

  var DEFAULT_PREFS = {
    volume: 0.8,
    muted: false,
    rate: 1,
    autoNext: true,
    blur: false,
    theater: false,
    sort: 'default',
    src: 'all',
    view: 'all',
    disguise: 'auto',
    subLang: '',
    seenKeys: false
  };

  function read(key, fallback) {
    var raw;
    try { raw = window.localStorage.getItem(NS + key); }
    catch (e) { persistent = false; raw = MEM[key] || null; }
    if (raw == null) return fallback;
    try {
      var v = JSON.parse(raw);
      return (v !== null && typeof v === 'object') ? v : fallback;
    } catch (e) { return fallback; }
  }

  function write(key, value) {
    var raw = JSON.stringify(value);
    MEM[key] = raw;
    try { window.localStorage.setItem(NS + key, raw); }
    catch (e) { persistent = false; }
  }

  /* ── 极简事件总线：让视图之间保持同步 ── */
  var listeners = {};
  function on(evt, fn) { (listeners[evt] = listeners[evt] || []).push(fn); }
  function emit(evt, payload) {
    (listeners[evt] || []).forEach(function (fn) {
      try { fn(payload); } catch (e) { console.error(e); }
    });
  }

  var progress = read('progress', {});
  var favorites = read('fav', {});
  var history = read('history', []);
  var bookmarks = read('bookmarks', {});
  var prefs = Object.assign({}, DEFAULT_PREFS, read('prefs', {}));
  if (!Array.isArray(history)) history = [];
  if (!bookmarks || typeof bookmarks !== 'object' || Array.isArray(bookmarks)) bookmarks = {};

  function round1(n) { return Math.round(n * 10) / 10; }

  var store = DR.store = {
    on: on,
    isPersistent: function () { return persistent; },

    /* ── 播放进度 ── */
    getProgress: function (id) {
      var p = progress[id];
      return p && typeof p.t === 'number' ? p : null;
    },

    /** 记录进度；接近结尾时自动标记为已看完 */
    setProgress: function (id, t, d) {
      if (!id || !isFinite(d) || d <= 0) return;
      t = Math.max(0, Math.min(isFinite(t) ? t : 0, d));
      progress[id] = { t: round1(t), d: round1(d), at: Date.now(), done: t >= d - 3 };
      write('progress', progress);
      emit('progress', { id: id });
    },

    markDone: function (id, d) {
      if (!id) return;
      if (!d || !isFinite(d)) { var p = progress[id]; d = p ? p.d : 0; }
      progress[id] = { t: round1(d), d: round1(d), at: Date.now(), done: true };
      write('progress', progress);
      emit('progress', { id: id });
    },

    clearProgress: function (id) {
      if (!progress[id]) return;
      delete progress[id];
      write('progress', progress);
      emit('progress', { id: id });
    },

    /** 正在看、还没看完的（按最近观看时间排序，阈值与播放器续播逻辑保持一致） */
    inProgress: function () {
      return Object.keys(progress)
        .map(function (id) { return { id: id, t: progress[id].t, d: progress[id].d, at: progress[id].at || 0, done: !!progress[id].done }; })
        .filter(function (p) { return !p.done && p.d > 0 && p.t > 3 && p.t < p.d - 4; })
        .sort(function (a, b) { return b.at - a.at; });
    },

    /* ── 收藏 ── */
    isFav: function (id) { return !!favorites[id]; },

    toggleFav: function (id) {
      var now = !favorites[id];
      if (now) favorites[id] = Date.now(); else delete favorites[id];
      write('fav', favorites);
      emit('fav', { id: id, on: now });
      return now;
    },

    favorites: function () {
      return Object.keys(favorites)
        .map(function (id) { return { id: id, at: favorites[id] }; })
        .sort(function (a, b) { return b.at - a.at; });
    },

    /* ── 观看历史 ── */
    pushHistory: function (id, t) {
      if (!id) return;
      var i = history.findIndex(function (h) { return h.id === id; });
      if (i >= 0) history.splice(i, 1);
      history.unshift({ id: id, at: Date.now(), t: Math.round(t || 0) });
      if (history.length > 400) history.length = 400;
      write('history', history);
      emit('history', { id: id });
    },

    history: function () { return history.slice(); },

    removeHistory: function (id) {
      var i = history.findIndex(function (h) { return h.id === id; });
      if (i < 0) return;
      history.splice(i, 1);
      write('history', history);
      emit('history', { id: id });
    },

    clearHistory: function () {
      history = [];
      write('history', history);
      emit('history', { cleared: true });
    },

    /* ── 精彩书签 ── */
    getBookmarks: function (id) {
      var list = bookmarks[id];
      if (!Array.isArray(list)) return [];
      return list.slice().sort(function (a, b) { return (a.t || 0) - (b.t || 0); });
    },

    addBookmark: function (id, t, label) {
      if (!id || !isFinite(t) || t < 0) return null;
      var list = Array.isArray(bookmarks[id]) ? bookmarks[id] : (bookmarks[id] = []);
      var item = {
        id: 'bm_' + Date.now().toString(36) + '_' + Math.random().toString(36).slice(2, 6),
        t: round1(t),
        label: String(label || '').trim().slice(0, 48),
        at: Date.now()
      };
      list.push(item);
      if (list.length > 100) {
        list.sort(function (a, b) { return (a.at || 0) - (b.at || 0); });
        list.splice(0, list.length - 100);
      }
      write('bookmarks', bookmarks);
      emit('bookmarks', { id: id, item: item });
      return item;
    },

    removeBookmark: function (id, bmId) {
      var list = bookmarks[id];
      if (!Array.isArray(list)) return;
      var next = list.filter(function (x) { return x && x.id !== bmId; });
      if (next.length === list.length) return;
      if (next.length) bookmarks[id] = next;
      else delete bookmarks[id];
      write('bookmarks', bookmarks);
      emit('bookmarks', { id: id, removed: bmId });
    },

    clearBookmarks: function (id) {
      if (!bookmarks[id]) return;
      delete bookmarks[id];
      write('bookmarks', bookmarks);
      emit('bookmarks', { id: id, cleared: true });
    },

    /* ── 偏好 ── */
    getPref: function (k) { return prefs[k]; },

    setPref: function (k, v) {
      if (prefs[k] === v) return;
      prefs[k] = v;
      write('prefs', prefs);
      emit('pref', { key: k, value: v });
    },

    /* ── 统计 ── */
    stats: function () {
      var done = 0, seconds = 0, watching = 0;
      Object.keys(progress).forEach(function (id) {
        var p = progress[id];
        if (!p) return;
        seconds += Math.min(p.t || 0, p.d || 0);
        if (p.done) done++;
        else if ((p.t || 0) > 5) watching++;
      });
      return {
        done: done,
        watching: watching,
        seconds: seconds,
        favorites: Object.keys(favorites).length,
        history: history.length
      };
    },

    /** 清单更新后，清掉已经不存在的视频留下的记录 */
    prune: function (valid) {
      var changed = false;
      Object.keys(progress).forEach(function (id) {
        if (!valid[id]) { delete progress[id]; changed = true; }
      });
      if (changed) write('progress', progress);
      changed = false;
      Object.keys(favorites).forEach(function (id) {
        if (!valid[id]) { delete favorites[id]; changed = true; }
      });
      if (changed) write('fav', favorites);
      var before = history.length;
      history = history.filter(function (h) { return valid[h.id]; });
      if (history.length !== before) write('history', history);
      changed = false;
      Object.keys(bookmarks).forEach(function (id) {
        if (!valid[id]) { delete bookmarks[id]; changed = true; }
      });
      if (changed) write('bookmarks', bookmarks);
    },

    /** 导出 / 导入（备份用） */
    exportAll: function () {
      return { version: 1, progress: progress, fav: favorites, history: history, bookmarks: bookmarks, prefs: prefs };
    },

    importAll: function (data) {
      if (!data || typeof data !== 'object') return false;
      if (data.progress && typeof data.progress === 'object') { progress = data.progress; write('progress', progress); }
      if (data.fav && typeof data.fav === 'object') { favorites = data.fav; write('fav', favorites); }
      if (Array.isArray(data.history)) { history = data.history; write('history', history); }
      if (data.bookmarks && typeof data.bookmarks === 'object' && !Array.isArray(data.bookmarks)) {
        bookmarks = data.bookmarks;
        write('bookmarks', bookmarks);
      }
      if (data.prefs && typeof data.prefs === 'object') {
        prefs = Object.assign({}, DEFAULT_PREFS, data.prefs);
        write('prefs', prefs);
      }
      emit('sync', {});
      return true;
    }
  };

  /* 多个标签页同时打开时，保持数据一致 */
  window.addEventListener('storage', function (e) {
    if (!e.key || e.key.indexOf(NS) !== 0) return;
    var key = e.key.slice(NS.length);
    if (key === 'progress') progress = read('progress', {});
    else if (key === 'fav') favorites = read('fav', {});
    else if (key === 'history') history = read('history', []);
    else if (key === 'bookmarks') bookmarks = read('bookmarks', {});
    else if (key === 'prefs') prefs = Object.assign({}, DEFAULT_PREFS, read('prefs', {}));
    emit('sync', { key: key });
  });
})();
