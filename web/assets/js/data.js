/* ==========================================================================
   拿我纸来 NWZL — 数据层
   读取 data/manifest.json（由 nwzl manifest build 生成），
   提供搜索、筛选、排序、播放列表与相邻剧集计算。
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR = window.DR || {};
  var data = DR.data = {};

  // 来源色：第一个用主色橙，第二个用点睛青，之后循环
  var SRC_COLORS = ['#ff8a1f', '#4fd8c8', '#ff6b8b', '#b6e36a', '#6ab8ff'];
  var collator = new Intl.Collator('zh-Hans-CN', { numeric: true, sensitivity: 'base' });

  data.videos = [];
  data.byId = {};
  data.sources = [];
  data.libraryName = '拿我纸来';
  data.librarySubtitle = 'NWZL';
  data.loaded = false;

  data.SORTS = [
    { val: 'default', label: '随机顺序' },
    { val: 'newest', label: '最新添加' },
    { val: 'oldest', label: '最早添加' },
    { val: 'longest', label: '时长最长' },
    { val: 'shortest', label: '时长最短' },
    { val: 'title', label: '标题 A → Z' },
    { val: 'largest', label: '体积最大' }
  ];

  function nat(a, b) { return collator.compare(a, b); }

  var CMP = {
    'default': function (a, b) { return (a.order - b.order); },
    newest: function (a, b) { return (b.mtime - a.mtime) || nat(a.sort, b.sort); },
    oldest: function (a, b) { return (a.mtime - b.mtime) || nat(a.sort, b.sort); },
    longest: function (a, b) { return (b.duration - a.duration) || nat(a.sort, b.sort); },
    shortest: function (a, b) { return (a.duration - b.duration) || nat(a.sort, b.sort); },
    title: function (a, b) { return nat(a.title, b.title) || nat(a.file, b.file); },
    largest: function (a, b) { return (b.size - a.size) || nat(a.sort, b.sort); }
  };
  data.CMP = CMP;

  function encodeRel(rel) {
    var s = String(rel == null ? '' : rel).replace(/\\/g, '/');
    return s.split('/').filter(function (p) { return p && p !== '.' && p !== '..'; }).map(encodeURIComponent).join('/');
  }

  function safeAsset(raw) {
    return DR.ui && DR.ui.safeUrl ? DR.ui.safeUrl(raw) : '';
  }

  function isHevcCodec(vcodec) {
    return /^(hevc|h265|hev1|hvc1)$/i.test(String(vcodec || '').trim());
  }

  function normalizeTags(raw) {
    if (!Array.isArray(raw)) return [];
    var seen = {}, out = [];
    raw.forEach(function (t) {
      var s = String(t == null ? '' : t).trim();
      if (!s || seen[s]) return;
      seen[s] = true;
      out.push(s);
    });
    return out;
  }

  function normalizeSubtitles(raw) {
    if (!Array.isArray(raw)) return [];
    var out = [];
    raw.forEach(function (s, idx) {
      if (!s || typeof s !== 'object') return;
      var candidate = s.url || s.src || '';
      var url = candidate ? safeAsset(candidate) : safeAsset(encodeRel(s.rel || ''));
      if (!url) return;
      out.push({
        url: url,
        label: String(s.label || s.name || s.lang || ('字幕 ' + (idx + 1))).trim(),
        lang: String(s.lang || '').trim().slice(0, 16),
        isDefault: !!(s['default'] || s.isDefault)
      });
    });
    return out;
  }

  function normalize(v, src) {
    var tags = normalizeTags(v.tags);
    var subtitles = normalizeSubtitles(v.subtitles);
    var width = +v.width || 0;
    var height = +v.height || 0;
    var vcodec = v.vcodec || '';
    return {
      id: String(v.id == null ? '' : v.id),
      src: src.id,
      srcName: src.name,
      srcColor: src.color,
      srcIndex: src.index,
      order: Math.random(),
      rel: v.rel || '',
      url: encodeRel(v.rel),
      file: v.file || '',
      title: v.title || v.file || '(未命名)',
      sort: v.sort || v.title || v.file || '',
      summary: v.summary || '',
      tags: tags,
      subtitles: subtitles,
      ep: v.ep == null ? null : +v.ep,
      size: +v.size || 0,
      mtime: +v.mtime || 0,
      duration: +v.duration || 0,
      width: width,
      height: height,
      is4k: Math.max(width, height) >= 3000,
      vcodec: vcodec,
      isHevc: isHevcCodec(vcodec),
      browserCompatible: v.browserCompatible !== false,
      fps: +v.fps || 0,
      bitrate: +v.bitrate || 0,
      poster: safeAsset(v.poster),
      sprite: safeAsset(v.sprite),
      spriteFrames: +v.spriteFrames || 0,
      spriteCols: +v.spriteCols || 0,
      spriteRows: +v.spriteRows || 0,
      ok: v.ok !== false,
      error: v.error || '',
      search: ((v.title || '') + ' ' + (v.file || '') + ' ' + src.name + (tags.length ? ' ' + tags.join(' ') : '')).toLowerCase()
    };
  }

  data.load = function () {
    return fetch('data/manifest.json', { cache: 'no-store', credentials: 'same-origin' })
      .then(function (r) {
        if (r.status === 401) {
          location.replace('/pin');
          throw new Error('需要口令验证');
        }
        if (!r.ok) throw new Error('HTTP ' + r.status);
        return r.json();
      })
      .then(function (m) {
        if (!m || !Array.isArray(m.videos)) throw new Error('清单格式不正确');

        var srcList = Array.isArray(m.sources) && m.sources.length ? m.sources : [];
        if (!srcList.length) {
          var seen = {};
          m.videos.forEach(function (v) { if (!seen[v.src]) { seen[v.src] = true; srcList.push({ id: v.src, name: v.srcName || v.src }); } });
        }
        var srcMap = {};
        data.sources = srcList.map(function (s, i) {
          var o = {
            id: s.id,
            name: s.name || s.id,
            dir: s.dir || s.name || s.id,
            count: 0,
            index: i,
            color: SRC_COLORS[i % SRC_COLORS.length]
          };
          srcMap[o.id] = o;
          return o;
        });

        data.videos = [];
        data.byId = {};
        m.videos.forEach(function (v) {
          var src = srcMap[v.src] || { id: v.src, name: v.srcName || v.src, index: 0, color: SRC_COLORS[0] };
          if (!srcMap[v.src]) { srcMap[v.src] = src; data.sources.push(src); }
          var item = normalize(v, src);
          src.count++;
          data.videos.push(item);
          data.byId[item.id] = item;
        });

        data.libraryName = (typeof m.libraryName === 'string' && m.libraryName.trim()) ? m.libraryName.trim() : '拿我纸来';
        data.librarySubtitle = (typeof m.librarySubtitle === 'string' && m.librarySubtitle.trim()) ? m.librarySubtitle.trim() : 'NWZL';
        data.generatedAt = m.generatedAt || 0;
        data.loaded = true;
        return data;
      });
  };

  data.sourceById = function (id) {
    for (var i = 0; i < data.sources.length; i++) if (data.sources[i].id === id) return data.sources[i];
    return null;
  };

  data.availableTags = function () {
    var counts = {};
    data.videos.forEach(function (v) {
      if (!v.tags || !v.tags.length) return;
      v.tags.forEach(function (t) { counts[t] = (counts[t] || 0) + 1; });
    });
    return Object.keys(counts)
      .map(function (t) { return { tag: t, count: counts[t] }; })
      .sort(function (a, b) { return (b.count - a.count) || nat(a.tag, b.tag); })
      .slice(0, 16);
  };

  /**
   * 按条件挑视频。
   * o.view: all | fav | history   o.src: all | 来源 id   o.q: 关键词   o.sort: 排序键
   * o.unseen / o.hd4k / o.hevc: boolean   o.tag: 标签字符串
   */
  data.select = function (o) {
    var store = DR.store;
    var list;

    if (o.view === 'fav' || o.view === 'history') {
      var order = {};
      var ids = o.view === 'fav'
        ? store.favorites().map(function (x) { return x.id; })
        : store.history().map(function (x) { return x.id; });
      ids.forEach(function (id, i) { order[id] = i; });
      list = data.videos.filter(function (v) { return order[v.id] !== undefined; });
      list.sort(function (a, b) { return order[a.id] - order[b.id]; });
    } else {
      list = data.videos.slice();
    }

    if (o.src && o.src !== 'all') {
      list = list.filter(function (v) { return v.src === o.src; });
    }

    if (o.unseen) {
      list = list.filter(function (v) {
        var p = store.getProgress(v.id);
        return !(p && p.done);
      });
    }

    if (o.hd4k) {
      list = list.filter(function (v) { return v.is4k; });
    }

    if (o.hevc) {
      list = list.filter(function (v) { return v.isHevc; });
    }

    if (o.tag) {
      list = list.filter(function (v) { return v.tags && v.tags.indexOf(o.tag) !== -1; });
    }

    var q = String(o.q || '').trim().toLowerCase();
    if (q) {
      var terms = q.split(/\s+/);
      list = list.filter(function (v) {
        return terms.every(function (t) { return v.search.indexOf(t) !== -1; });
      });
    }

    if (o.view !== 'fav' && o.view !== 'history') {
      list.sort(CMP[o.sort] || CMP['default']);
    }
    return list;
  };

  /** 某个来源的全部视频，按集数自然顺序（侧栏播放列表 / 上一集下一集） */
  data.playlist = function (srcId) {
    return data.videos
      .filter(function (v) { return v.src === srcId; })
      .sort(function (a, b) { return nat(a.sort, b.sort) || nat(a.file, b.file); });
  };

  /** 同一来源里的上一集 / 下一集（跳过无法读取的文件） */
  data.neighbors = function (v) {
    var list = data.playlist(v.src).filter(function (x) { return x.ok; });
    var i = list.findIndex(function (x) { return x.id === v.id; });
    return {
      prev: i > 0 ? list[i - 1] : null,
      next: i >= 0 && i < list.length - 1 ? list[i + 1] : null,
      index: i,
      total: list.length
    };
  };

  /** 随机挑一个（可排除若干 id） */
  data.random = function (exclude) {
    exclude = exclude || [];
    var pool = data.videos.filter(function (v) { return v.ok && exclude.indexOf(v.id) === -1; });
    if (!pool.length) pool = data.videos.filter(function (v) { return v.ok; });
    return pool.length ? pool[Math.floor(Math.random() * pool.length)] : null;
  };

  data.shuffle = function (list) {
    var a = list.slice();
    for (var i = a.length - 1; i > 0; i--) {
      var j = Math.floor(Math.random() * (i + 1));
      var t = a[i]; a[i] = a[j]; a[j] = t;
    }
    return a;
  };

  data.sumDuration = function (list) {
    return list.reduce(function (s, v) { return s + (v.ok ? v.duration : 0); }, 0);
  };
})();
