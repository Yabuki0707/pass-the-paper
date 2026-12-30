/* ==========================================================================
   拿我纸来 NWZL — 播放器
   自定义控件、进度记忆、连播、画中画、环境光、键盘快捷键、媒体键
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR, ui = DR.ui, store = DR.store, data = DR.data;
  var player = DR.player = {};

  var RATES = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2];
  var RING = 2 * Math.PI * 16;       // 倒计时圆环周长

  var built = false;
  var els = {};
  var video, stage, wrap;
  var cur = null;
  var playlist = [];
  var nb = { prev: null, next: null, index: -1, total: 0 };
  var onlyUnseen = false;
  var speedMenu = null;
  var ccMenu = null;
  var loopA = null, loopB = null;
  var HOLD_MS = 350;
  var brightness = 1;
  var boosted = false;
  var boostRateBackup = 1;
  var suppressClickUntil = 0;
  var suppressContextUntil = 0;
  var suppressMoveUntil = 0;
  var hidePoint = null;
  var lastMousePos = null;
  var tapTimer = 0;
  var touch = {
    active: false,
    id: null,
    startX: 0,
    startY: 0,
    startTime: 0,
    startVol: 0,
    startBright: 1,
    mode: '',         // '' | 'vol' | 'bright' | 'boost'
    moved: false,
    longTimer: 0,
    lastTapAt: 0,
    lastTapZone: ''
  };
  var mouse = {
    active: false,
    id: null,
    startX: 0,
    startY: 0,
    moved: false,
    mode: '',         // '' | 'boost'
    longTimer: 0
  };

  var drag = null;                   // 拖动进度条时的状态
  var idleTimer = 0, osdTimer = 0, countTimer = 0, ambTimer = 0;
  var lastSave = 0, lastHist = 0, seekRaf = 0, pendingSeek = null;
  var resumeAt = 0;
  var expectError = false;
  var lastSec = -1;

  /* ── 构建 DOM（首次进入播放页时） ────────────────────────── */

  function build() {
    var root = document.getElementById('view-player');
    root.innerHTML =
      '<div class="page"><div class="player" id="player">' +
        '<div class="player__main">' +
          '<div class="stage-wrap" id="stage-wrap">' +
            '<canvas class="stage__amb" id="amb" width="48" height="27" aria-hidden="true"></canvas>' +
            '<div class="stage is-paused show-ui" id="stage">' +
              '<video id="video" playsinline preload="auto"></video>' +
              '<div class="stage__scrim"></div>' +
              '<div class="stage__top"><span class="src" id="st-src"></span><span class="stage__title" id="st-title"></span></div>' +
              '<button class="bigplay" id="bigplay" type="button" aria-label="播放">' + DR.icon('play') + '</button>' +
              '<div class="stage__pulse" id="pulse" aria-hidden="true"></div>' +
              '<div class="osd" id="osd" aria-live="polite"></div>' +
              '<div class="stage__loader" aria-hidden="true"><i></i></div>' +
              '<div class="stage__error" id="stage-error" role="alert"></div>' +
              '<div class="upnext glass" id="upnext" role="status">' +
                '<a class="upnext__cover" id="up-cover" href="#/">' +
                  '<img alt="" id="up-img">' +
                  '<svg class="upnext__ring" viewBox="0 0 40 40" aria-hidden="true">' +
                    '<circle class="bg" cx="20" cy="20" r="16"/>' +
                    '<circle class="fg" id="up-ring" cx="20" cy="20" r="16" stroke-dasharray="' + RING.toFixed(2) + '" stroke-dashoffset="0"/>' +
                  '</svg>' +
                '</a>' +
                '<div class="upnext__body">' +
                  '<span class="upnext__kicker" id="up-kicker">即将播放</span>' +
                  '<span class="upnext__title" id="up-title"></span>' +
                  '<div class="upnext__actions">' +
                    '<button class="chip chip--xs" id="up-go" type="button">立即播放</button>' +
                    '<button class="chip chip--xs" id="up-cancel" type="button">取消</button>' +
                  '</div>' +
                '</div>' +
              '</div>' +
              '<div class="ctl glass" id="ctl">' +
                '<div class="pbar" id="pbar" role="slider" tabindex="0" aria-label="播放进度" aria-valuemin="0" aria-valuemax="100" aria-valuenow="0">' +
                  '<div class="pbar__track"><i class="pbar__buffer" id="pbuf"></i><i class="pbar__loop" id="ploop" hidden></i><i class="pbar__played"></i></div>' +
                  '<span class="pbar__marks" id="pbar-marks"></span>' +
                  '<i class="pbar__thumb"></i>' +
                  '<div class="pbar__tip" id="ptip"><div class="pbar__shot" id="pshot"></div><span class="pbar__time" id="ptime">0:00</span></div>' +
                '</div>' +
                '<div class="ctl__row">' +
                  '<button class="ctl__btn ctl__btn--play" id="c-play" type="button" aria-label="播放" data-tip="播放 / 暂停" data-key="Space">' + DR.icon('play') + '</button>' +
                  '<button class="ctl__btn" id="c-prev" type="button" aria-label="上一集" data-tip="上一集" data-key="Shift+N">' + DR.icon('prev') + '</button>' +
                  '<button class="ctl__btn" id="c-next" type="button" aria-label="下一集" data-tip="下一集" data-key="N">' + DR.icon('next') + '</button>' +
                  '<div class="vol" id="vol">' +
                    '<button class="ctl__btn" id="c-mute" type="button" aria-label="静音" data-tip="静音" data-key="M">' + DR.icon('volume') + '</button>' +
                    '<div class="vol__slider"><input type="range" id="c-vol" min="0" max="1" step="0.01" value="0.8" aria-label="音量"></div>' +
                  '</div>' +
                  '<div class="ctl__time"><span id="t-cur">0:00</span><b>/</b><span id="t-dur">0:00</span></div>' +
                  '<div class="ctl__spacer"></div>' +
                  '<div class="menu menu--up" id="cc-menu" hidden>' +
                    '<button class="ctl__btn menu__btn" id="c-cc" type="button" aria-haspopup="listbox" aria-expanded="false" aria-label="字幕" data-tip="字幕">' + DR.icon('subtitles') + '<span class="sr-only menu__label">字幕</span></button>' +
                    '<div class="menu__pop glass" role="listbox" aria-label="字幕轨道"></div>' +
                  '</div>' +
                  '<div class="menu menu--up" id="speed-menu">' +
                    '<button class="ctl__btn ctl__btn--text menu__btn" id="c-speed" type="button" aria-haspopup="listbox" aria-expanded="false" aria-label="播放速度" data-tip="倍速" data-key="- ="><span class="menu__label">1×</span></button>' +
                    '<div class="menu__pop glass" role="listbox" aria-label="播放速度">' +
                      RATES.map(function (r) {
                        return '<button class="menu__item" type="button" role="option" data-val="' + r + '" data-label="' + r + '×" aria-checked="false"><span>' + r + '×</span>' + DR.icon('check') + '</button>';
                      }).join('') +
                    '</div>' +
                  '</div>' +
                  '<button class="ctl__btn" id="c-pip" type="button" aria-label="画中画" aria-pressed="false" data-tip="画中画" data-key="I">' + DR.icon('pip') + '</button>' +
                  '<button class="ctl__btn" id="c-theater" type="button" aria-label="剧场模式" aria-pressed="false" data-tip="剧场模式" data-key="T">' + DR.icon('theater') + '</button>' +
                  '<button class="ctl__btn" id="c-fs" type="button" aria-label="全屏" data-tip="全屏" data-key="F">' + DR.icon('fullscreen') + '</button>' +
                '</div>' +
              '</div>' +
            '</div>' +
          '</div>' +
          '<div class="pinfo" id="pinfo"></div>' +
          '<section class="rail" id="rail" aria-label="随便看看"></section>' +
        '</div>' +
        '<aside class="side" id="side" aria-label="播放列表"></aside>' +
      '</div></div>';

    [
      'player', 'stage-wrap', 'amb', 'stage', 'video', 'bigplay', 'pulse', 'osd', 'stage-error',
      'upnext', 'up-cover', 'up-img', 'up-ring', 'up-kicker', 'up-title', 'up-go', 'up-cancel',
      'ctl', 'pbar', 'pbuf', 'ploop', 'pbar-marks', 'ptip', 'pshot', 'ptime',
      'c-play', 'c-prev', 'c-next', 'c-mute', 'c-vol', 'vol', 't-cur', 't-dur',
      'cc-menu', 'c-cc', 'speed-menu', 'c-speed', 'c-pip', 'c-theater', 'c-fs', 'pinfo', 'rail', 'side',
      'st-src', 'st-title'
    ].forEach(function (id) { els[id] = document.getElementById(id); });

    video = els.video;
    stage = els.stage;
    wrap = els['stage-wrap'];

    speedMenu = ui.menu(els['speed-menu'], function (val) {
      setRate(parseFloat(val));
      osd('speed', val + '×');
      poke();
    });

    ccMenu = ui.menu(els['cc-menu'], function (val) {
      selectSubtitle(val, true);
      poke();
    });

    store.on('bookmarks', function (e) {
      if (cur && e && e.id === cur.id) {
        renderBookmarkPanel();
        renderPbarMarkers();
      }
    });
    store.on('sync', function () {
      if (cur) {
        renderBookmarkPanel();
        renderPbarMarkers();
      }
    });

    if (!document.pictureInPictureEnabled) els['c-pip'].hidden = true;

    bind();
    built = true;
  }

  /* ── 事件绑定 ────────────────────────────────────────────── */

  function bind() {
    video.addEventListener('loadedmetadata', onMeta);
    video.addEventListener('canplay', function () { stage.classList.remove('is-loading'); });
    video.addEventListener('playing', function () { stage.classList.remove('is-loading'); });
    video.addEventListener('waiting', function () { if (!video.paused && !drag) stage.classList.add('is-loading'); });
    video.addEventListener('timeupdate', onTime);
    video.addEventListener('progress', updateBuffer);
    video.addEventListener('play', onPlay);
    video.addEventListener('pause', onPause);
    video.addEventListener('ended', onEnded);
    video.addEventListener('error', onError);
    video.addEventListener('seeked', function () { updateBuffer(); drawAmb(); });
    video.addEventListener('volumechange', syncVolumeUI);
    video.addEventListener('ratechange', syncRateUI);
    video.addEventListener('enterpictureinpicture', syncPip);
    video.addEventListener('leavepictureinpicture', syncPip);

    video.addEventListener('click', function () {
      if (performance.now() < suppressClickUntil) return;
      if (menuOpen()) {
        closeMenus();
        poke();
        return;
      }
      clearTimeout(tapTimer);
      tapTimer = setTimeout(function () {
        tapTimer = 0;
        toggleUi();
      }, 220);
    });
    video.addEventListener('dblclick', function () {
      clearTimeout(tapTimer);
      tapTimer = 0;
      if (performance.now() < suppressClickUntil) return;
      toggleFs();
    });
    els.bigplay.addEventListener('click', toggle);

    stage.addEventListener('pointermove', function (e) {
      if (e.pointerType !== 'mouse' && e.pointerType !== 'pen') return;
      lastMousePos = { x: e.clientX, y: e.clientY };
      if (mouse.active && e.pointerId === mouse.id) {
        if (!mouse.moved && (Math.abs(e.clientX - mouse.startX) > 10 || Math.abs(e.clientY - mouse.startY) > 10)) {
          mouse.moved = true;
          clearTimeout(mouse.longTimer);
          mouse.longTimer = 0;
        }
      }
      if (mouse.mode === 'boost') return;
      if (isGestureExcluded(e.target)) {
        poke();
        return;
      }
      if (performance.now() < suppressMoveUntil) return;
      if (hidePoint) {
        if (Math.abs(e.clientX - hidePoint.x) <= 4 && Math.abs(e.clientY - hidePoint.y) <= 4) return;
        hidePoint = null;
      }
      poke();
    });
    stage.addEventListener('pointerdown', function (e) {
      if (isGestureExcluded(e.target)) {
        poke();
        return;
      }
      if (e.pointerType !== 'mouse' || e.button !== 0 || !cur || !cur.ok) return;
      clearMouseHold();
      mouse.active = true;
      mouse.id = e.pointerId;
      mouse.startX = e.clientX;
      mouse.startY = e.clientY;
      mouse.moved = false;
      mouse.mode = '';
      mouse.longTimer = setTimeout(function () {
        if (!mouse.active || mouse.moved || video.paused || !cur || !cur.ok) return;
        mouse.mode = 'boost';
        startBoost();
      }, HOLD_MS);
    });
    stage.addEventListener('pointerup', endMouseHold);
    stage.addEventListener('pointercancel', endMouseHold);
    window.addEventListener('pointerup', endMouseHold);
    window.addEventListener('blur', cancelAllGestures);
    stage.addEventListener('pointerleave', function (e) {
      if (e.pointerType !== 'mouse' && e.pointerType !== 'pen') return;
      if (mouse.active) return;
      if (!video.paused && !drag && !menuOpen()) stage.classList.remove('show-ui');
    });
    stage.addEventListener('selectstart', function (e) {
      if (!isGestureExcluded(e.target)) e.preventDefault();
    });
    stage.addEventListener('dragstart', function (e) {
      if (e.target === video) e.preventDefault();
    });
    stage.addEventListener('contextmenu', function (e) {
      if (isGestureExcluded(e.target)) return;
      if (touch.active || boosted || performance.now() < suppressContextUntil) {
        e.preventDefault();
      }
    });

    bindTouchGestures();

    // 进度条：拖动 + 悬停预览
    els.pbar.addEventListener('pointerdown', function (e) {
      if (e.pointerType === 'mouse' && e.button !== 0) return;
      if (!duration()) return;
      drag = { wasPlaying: !video.paused && !video.ended, t: 0 };
      try { els.pbar.setPointerCapture(e.pointerId); } catch (err) { /* 忽略 */ }
      els.pbar.classList.add('is-drag');
      if (drag.wasPlaying) video.pause();
      dragSeek(e);
      poke();
    });
    els.pbar.addEventListener('pointermove', function (e) {
      if (drag) dragSeek(e); else showTip(e);
    });
    els.pbar.addEventListener('pointerup', endDrag);
    els.pbar.addEventListener('pointercancel', endDrag);

    // 按钮
    els['c-play'].addEventListener('click', toggle);
    els['c-prev'].addEventListener('click', function () { goNeighbor(-1); });
    els['c-next'].addEventListener('click', function () { goNeighbor(1); });
    els['c-mute'].addEventListener('click', toggleMute);
    els['c-vol'].addEventListener('input', function () { setVolume(parseFloat(els['c-vol'].value)); });
    els['c-vol'].addEventListener('change', function () { els['c-vol'].blur(); });
    els['c-pip'].addEventListener('click', togglePip);
    els['c-theater'].addEventListener('click', toggleTheater);
    els['c-fs'].addEventListener('click', toggleFs);

    els['up-go'].addEventListener('click', function () { if (nb.next) DR.go('v/' + encodeURIComponent(nb.next.id)); });
    els['up-cancel'].addEventListener('click', function () { clearCountdown(); });

    document.addEventListener('fullscreenchange', function () {
      var on = document.fullscreenElement === stage;
      stage.classList.toggle('is-fs', on);
      setIcon(els['c-fs'], on ? 'fullscreen-exit' : 'fullscreen');
      els['c-fs'].setAttribute('aria-label', on ? '退出全屏' : '全屏');
      els['c-fs'].setAttribute('data-tip', on ? '退出全屏' : '全屏');
      poke();
    });

    // 信息区 / 侧栏 / 推荐 的动作
    els.pinfo.addEventListener('click', onAction);
    els.side.addEventListener('click', onAction);
    els.rail.addEventListener('click', onAction);
    els['stage-error'].addEventListener('click', onAction);
    els.side.addEventListener('change', function (e) {
      if (e.target && e.target.id === 'autonext') {
        store.setPref('autoNext', e.target.checked);
        ui.toast(e.target.checked ? '自动连播已开启' : '自动连播已关闭', { icon: 'next' });
      }
    });

    els.rail.addEventListener('error', function (e) {
      if (e.target && e.target.tagName === 'IMG') {
        var c = e.target.closest('.card');
        if (c) c.classList.add('is-broken');
      }
    }, true);
  }

  function onAction(e) {
    var t = e.target.closest ? e.target.closest('[data-act]') : null;
    if (!t || !cur) return;
    switch (t.dataset.act) {
      case 'fav': toggleFav(t); break;
      case 'done': markDone(); break;
      case 'reset': clearProgress(); break;
      case 'copy': copyLink(); break;
      case 'prev': goNeighbor(-1); break;
      case 'next': goNeighbor(1); break;
      case 'unseen':
        onlyUnseen = !onlyUnseen;
        t.setAttribute('aria-pressed', onlyUnseen ? 'true' : 'false');
        refreshPlaylist();
        break;
      case 'reroll': renderRail(); break;
      case 'retry':
        if (cur.ok) { hideError(); video.load(); play(); } else location.reload();
        break;
      case 'back': DR.go(''); break;
      case 'loop-a': setLoopA(); break;
      case 'loop-b': setLoopB(); break;
      case 'loop-clear': clearLoop(); break;
      case 'bm-add': addBookmark(); break;
      case 'bm-jump':
        var jt = parseFloat(t.dataset.t);
        if (isFinite(jt)) { seekTo(jt); osd('bookmark', ui.fmtTime(jt)); }
        break;
      case 'bm-del':
        if (t.dataset.bmId) {
          store.removeBookmark(cur.id, t.dataset.bmId);
          ui.toast('书签已删除', { icon: 'trash' });
        }
        break;
    }
  }

  /* ── 打开 / 关闭 ─────────────────────────────────────────── */

  player.open = function (id, opts) {
    if (!built) build();
    opts = opts || {};
    clearCountdown();
    cancelAllGestures();
    loopA = null;
    loopB = null;
    hideError();
    stopAmb();
    wrap.classList.remove('has-amb');
    stage.classList.remove('is-ended', 'is-loading');
    stage.classList.add('is-paused');
    setPlayIcon(false);

    var v = data.byId[id];
    cur = v || null;

    if (!v) {
      expectError = true;
      video.removeAttribute('src');
      video.load();
      showError('notfound');
      els.pinfo.innerHTML = '';
      els.rail.innerHTML = '';
      els.side.innerHTML = '<div class="side__card glass"><div class="side__head"><span class="side__kicker">播放列表</span></div><p class="nextcard__empty">没有可播放的视频。</p></div>';
      mountSubtitles([]);
      DR.applyTitle('找不到视频 — ' + (data.libraryName || '拿我纸来'));
      return;
    }

    playlist = data.playlist(v.src);
    nb = data.neighbors(v);
    applyTheater();

    if (!v.ok) {
      expectError = true;
      mountSubtitles([]);
      video.removeAttribute('src');
      video.load();
      showError('play', v.error);
    } else {
      expectError = false;
      var p = store.getProgress(v.id);
      resumeAt = (!opts.restart && p && !p.done && p.t > 3 && p.t < p.d - 4) ? p.t : 0;
      stage.classList.add('is-loading');
      var rate = store.getPref('rate') || 1;
      video.defaultPlaybackRate = rate;
      video.src = v.url;
      mountSubtitles(v.subtitles || []);
      video.load();
      video.playbackRate = rate;
      applyVolume();
      play();
      if (resumeAt) {
        ui.toast('已从 ' + ui.fmtTime(resumeAt) + ' 继续播放', {
          icon: 'history',
          action: '从头播放',
          duration: 5200,
          onAction: function () { if (cur === v) { video.currentTime = 0; play(); } }
        });
      }
    }

    renderInfo();
    renderSide();
    renderRail();
    renderPbarMarkers();
    els['st-src'].innerHTML = '<i class="dot" style="--c:' + v.srcColor + '"></i>' + ui.esc(v.srcName);
    els['st-title'].textContent = v.title;
    DR.applyTitle(v.title + ' — ' + (data.libraryName || '拿我纸来'));
    lastSec = -1;
    updateUI();
    window.scrollTo(0, 0);
    poke();
  };

  player.close = function () {
    if (!built) return;
    persist(true);
    clearCountdown();
    cancelAllGestures();
    stopAmb();
    clearTimeout(idleTimer);
    loopA = null;
    loopB = null;
    var inPip = document.pictureInPictureElement === video;
    cur = null;
    if (!inPip) {
      video.pause();
      mountSubtitles([]);
      video.removeAttribute('src');
      video.load();
    }
  };

  player.flush = function () { if (built) persist(true); };
  player.currentId = function () { return cur ? cur.id : null; };
  player.current = function () { return cur; };

  /* ── 视频事件 ────────────────────────────────────────────── */

  function onMeta() {
    if (!cur) return;
    var d = video.duration;
    if (isFinite(d) && d > 0) cur.duration = d;
    if (resumeAt > 0 && isFinite(d)) {
      try { video.currentTime = Math.min(resumeAt, Math.max(0, d - 1)); } catch (e) { /* 忽略 */ }
    }
    resumeAt = 0;
    lastSec = -1;
    updateUI();
    updateBuffer();
    renderInfo();
    renderPbarMarkers();
    reapplySubtitlePref();
    updateMediaSession();
  }

  function onTime() {
    if (!drag && loopA !== null && loopB !== null && loopB > loopA && video.currentTime >= loopB) {
      video.currentTime = loopA;
    }
    if (!drag) updateUI();
    maybeSave();
  }

  function onPlay() {
    stage.classList.remove('is-paused', 'is-ended', 'is-loading');
    setPlayIcon(true);
    setBigIcon();
    poke();
    startAmb();
    if (cur) store.pushHistory(cur.id, video.currentTime || 0);
    lastHist = performance.now();
  }

  function onPause() {
    cancelAllGestures();
    stage.classList.add('is-paused');
    setPlayIcon(false);
    poke();
    stopAmb();
    drawAmb();
    persist(true);
  }

  function onEnded() {
    if (!cur) return;
    stage.classList.add('is-ended');
    setBigIcon();
    var d = duration();
    store.markDone(cur.id, d);
    store.pushHistory(cur.id, d);
    updateUI();
    renderInfo();
    refreshPlaylist();

    if (nb.next) {
      if (store.getPref('autoNext')) startCountdown(nb.next);
      else showManualNext(nb.next);
    } else {
      ui.toast('已经是最后一集', { icon: 'check' });
    }
  }

  function onError() {
    if (!cur || expectError) return;
    var code = video.error ? video.error.code : 0;
    var msg = code === 3 ? '解码失败：浏览器无法解码这个视频的编码。'
      : code === 2 ? '读取文件时出错。'
      : '文件无法读取，可能尚未下载完成或已被移走。';
    showError('play', msg);
  }

  /* ── 播放控制 ────────────────────────────────────────────── */

  function duration() {
    var d = video.duration;
    return isFinite(d) && d > 0 ? d : (cur ? cur.duration : 0);
  }

  function play() {
    var p = video.play();
    if (p && p.catch) p.catch(function () { /* 自动播放被拦截：保持暂停，等待用户点击 */ });
  }

  function toggle() {
    if (!cur || !cur.ok) return;
    if (video.paused || video.ended) play(); else video.pause();
    pulse(video.paused ? 'pause' : 'play');
  }

  function seekTo(t) {
    var d = duration();
    if (!d) return;
    video.currentTime = ui.clamp(t, 0, Math.max(0, d - 0.05));
    if (!drag) updateUI();
  }

  function seekBy(delta) {
    seekTo((video.currentTime || 0) + delta);
    osd(delta > 0 ? 'forward' : 'back', (delta > 0 ? '+' : '−') + Math.abs(delta) + ' 秒');
  }

  function frameStep(dir) {
    if (!video.paused) video.pause();
    var fps = cur && cur.fps ? cur.fps : 30;
    seekTo((video.currentTime || 0) + dir / fps);
    osd('film', dir > 0 ? '下一帧' : '上一帧');
  }

  function setVolume(v) {
    v = ui.clamp(Math.round(v * 100) / 100, 0, 1);
    video.volume = v;
    if (v > 0 && video.muted) video.muted = false;
    store.setPref('volume', v);
    store.setPref('muted', video.muted);
    syncVolumeUI();
  }

  function toggleMute() {
    video.muted = !video.muted;
    if (!video.muted && video.volume === 0) video.volume = 0.5;
    store.setPref('muted', video.muted);
    syncVolumeUI();
    osd(video.muted ? 'volume-mute' : 'volume', video.muted ? '静音' : Math.round(video.volume * 100) + '%');
  }

  function applyVolume() {
    video.volume = ui.clamp(store.getPref('volume'), 0, 1);
    video.muted = !!store.getPref('muted');
    syncVolumeUI();
  }

  function syncVolumeUI() {
    var v = video.muted ? 0 : video.volume;
    els['c-vol'].value = v;
    els['c-vol'].style.setProperty('--v', (v * 100).toFixed(0) + '%');
    setIcon(els['c-mute'], v === 0 ? 'volume-mute' : v < 0.5 ? 'volume-low' : 'volume');
    els['c-mute'].setAttribute('aria-label', v === 0 ? '取消静音' : '静音');
  }

  function setRate(r) {
    r = ui.clamp(r, 0.25, 4);
    video.defaultPlaybackRate = r;
    video.playbackRate = r;
    store.setPref('rate', r);
    syncRateUI();
  }

  function stepRate(dir) {
    var i = RATES.indexOf(video.playbackRate);
    if (i < 0) i = RATES.indexOf(1);
    i = ui.clamp(i + dir, 0, RATES.length - 1);
    setRate(RATES[i]);
    osd('speed', RATES[i] + '×');
  }

  function syncRateUI() {
    if (boosted) return;
    var r = video.playbackRate || 1;
    els['c-speed'].querySelector('.menu__label').textContent = r + '×';
    if (speedMenu) speedMenu.setValue(String(r), r + '×');
  }

  function menuOpen() {
    return (speedMenu && speedMenu.isOpen()) || (ccMenu && ccMenu.isOpen());
  }

  function closeMenus() {
    if (speedMenu && speedMenu.isOpen()) speedMenu.close();
    if (ccMenu && ccMenu.isOpen()) ccMenu.close();
  }

  /* ── 字幕轨道 ────────────────────────────────────────────── */

  var curSubs = [];
  var curSubVal = 'off';

  function mountSubtitles(subs) {
    Array.prototype.slice.call(video.querySelectorAll('track')).forEach(function (tr) { tr.remove(); });
    curSubs = (Array.isArray(subs) ? subs : []).filter(function (s) {
      return s && ui.safeUrl(s.url);
    });
    var ccWrap = els['cc-menu'];
    if (!ccWrap) return;

    if (!curSubs.length) {
      curSubVal = 'off';
      ccWrap.hidden = true;
      ccWrap.querySelector('.menu__pop').innerHTML = '';
      els['c-cc'].setAttribute('aria-pressed', 'false');
      return;
    }

    var popHtml = '<button class="menu__item" type="button" role="option" data-val="off" data-label="关闭" aria-checked="false"><span>关闭字幕</span>' + DR.icon('check') + '</button>';
    curSubs.forEach(function (sub, idx) {
      var safeSrc = ui.safeUrl(sub.url);
      var tr = document.createElement('track');
      tr.kind = 'subtitles';
      tr.src = safeSrc;
      tr.label = sub.label;
      if (sub.lang) tr.srclang = sub.lang;
      if (sub.isDefault) tr.default = true;
      video.appendChild(tr);
      popHtml += '<button class="menu__item" type="button" role="option" data-val="' + idx + '" data-label="' + ui.esc(sub.label) + '" aria-checked="false"><span>' + ui.esc(sub.label) + '</span>' + DR.icon('check') + '</button>';
    });
    ccWrap.querySelector('.menu__pop').innerHTML = popHtml;
    ccWrap.hidden = false;
    reapplySubtitlePref();
  }

  function reapplySubtitlePref() {
    if (!curSubs.length) return;
    var pref = store.getPref('subLang');
    var chosen = 'off';
    if (pref === 'off') {
      chosen = 'off';
    } else if (pref) {
      for (var i = 0; i < curSubs.length; i++) {
        if (curSubs[i].lang === pref || curSubs[i].label === pref) { chosen = String(i); break; }
      }
    }
    if (chosen === 'off' && pref !== 'off') {
      for (var j = 0; j < curSubs.length; j++) {
        if (curSubs[j].isDefault) { chosen = String(j); break; }
      }
    }
    selectSubtitle(chosen, false);
  }

  function selectSubtitle(val, savePref) {
    curSubVal = val;
    var activeIdx = val === 'off' ? -1 : parseInt(val, 10);
    var tracks = video.textTracks;
    for (var i = 0; i < tracks.length; i++) {
      tracks[i].mode = (i === activeIdx) ? 'showing' : 'disabled';
    }
    var label = (activeIdx >= 0 && curSubs[activeIdx]) ? curSubs[activeIdx].label : '关闭';
    if (ccMenu) ccMenu.setValue(val, label);
    els['c-cc'].setAttribute('aria-pressed', activeIdx >= 0 ? 'true' : 'false');
    if (savePref) {
      var prefVal = (activeIdx >= 0 && curSubs[activeIdx])
        ? (curSubs[activeIdx].lang || curSubs[activeIdx].label)
        : 'off';
      store.setPref('subLang', prefVal);
      osd('subtitles', activeIdx >= 0 ? ('字幕：' + label) : '字幕已关闭');
    }
  }

  /* ── A-B 循环与书签 ──────────────────────────────────────── */

  function setLoopA() {
    if (!cur || !cur.ok) return;
    var t = video.currentTime || 0;
    loopA = Math.max(0, Math.round(t * 10) / 10);
    if (loopB !== null && loopB <= loopA) loopB = null;
    renderPbarMarkers();
    renderLoopControls();
    osd('repeat', '起点 A ' + ui.fmtTime(loopA));
  }

  function setLoopB() {
    if (!cur || !cur.ok) return;
    var t = Math.round((video.currentTime || 0) * 10) / 10;
    if (loopA === null) {
      loopA = 0;
    }
    if (t <= loopA) {
      ui.toast('终点 B 需要大于起点 A', { icon: 'repeat' });
      return;
    }
    loopB = t;
    renderPbarMarkers();
    renderLoopControls();
    osd('repeat', '循环 ' + ui.fmtTime(loopA) + ' – ' + ui.fmtTime(loopB));
  }

  function clearLoop() {
    if (loopA === null && loopB === null) return;
    loopA = null;
    loopB = null;
    renderPbarMarkers();
    renderLoopControls();
    osd('repeat', '已清除 A-B 循环');
  }

  function addBookmark() {
    if (!cur || !cur.ok) return;
    var t = video.currentTime || 0;
    var label = '书签 ' + ui.fmtTime(t);
    var item = store.addBookmark(cur.id, t, label);
    if (!item) return;
    osd('bookmark', '已添加书签 ' + ui.fmtTime(item.t));
    ui.toast('已记录精彩时刻 ' + ui.fmtTime(item.t), {
      icon: 'bookmark',
      action: '撤销',
      onAction: function () { if (cur) store.removeBookmark(cur.id, item.id); }
    });
  }

  function renderPbarMarkers() {
    var d = duration();
    if (els.ploop) {
      if (d > 0 && loopA !== null && loopB !== null && loopB > loopA) {
        els.ploop.hidden = false;
        els.ploop.style.left = ((loopA / d) * 100).toFixed(2) + '%';
        els.ploop.style.width = (((loopB - loopA) / d) * 100).toFixed(2) + '%';
      } else {
        els.ploop.hidden = true;
      }
    }
    if (els['pbar-marks']) {
      if (!cur || !d) { els['pbar-marks'].innerHTML = ''; return; }
      var html = '';
      if (loopA !== null) {
        html += '<i class="pbar__pin pbar__pin--loop" style="left:' + ui.clamp((loopA / d) * 100, 0, 100).toFixed(2) + '%" title="A"></i>';
      }
      if (loopB !== null) {
        html += '<i class="pbar__pin pbar__pin--loop" style="left:' + ui.clamp((loopB / d) * 100, 0, 100).toFixed(2) + '%" title="B"></i>';
      }
      store.getBookmarks(cur.id).forEach(function (bm) {
        var pct = ui.clamp((bm.t / d) * 100, 0, 100).toFixed(2);
        html += '<i class="pbar__pin pbar__pin--bm" style="left:' + pct + '%" title="' + ui.esc(bm.label || ui.fmtTime(bm.t)) + '"></i>';
      });
      els['pbar-marks'].innerHTML = html;
    }
  }

  function loopControlsHTML() {
    var hasLoop = loopA !== null || loopB !== null;
    return '<button class="chip chip--xs' + (loopA !== null ? ' is-active' : '') + '" type="button" data-act="loop-a" aria-pressed="' + (loopA !== null ? 'true' : 'false') + '" data-tip="设置 A 点" data-key="[">' +
        DR.icon('repeat', 'ic--sm') + (loopA !== null ? 'A ' + ui.fmtTime(loopA) : '设 A') + '</button>' +
      '<button class="chip chip--xs' + (loopB !== null ? ' is-active' : '') + '" type="button" data-act="loop-b" aria-pressed="' + (loopB !== null ? 'true' : 'false') + '" data-tip="设置 B 点" data-key="]">' +
        (loopB !== null ? 'B ' + ui.fmtTime(loopB) : '设 B') + '</button>' +
      (hasLoop ? '<button class="chip chip--xs" type="button" data-act="loop-clear" data-tip="清除循环" data-key="\\">清除</button>' : '');
  }

  function renderLoopControls() {
    var box = document.getElementById('loop-bar');
    if (box) box.innerHTML = loopControlsHTML();
  }

  function bookmarksHTML() {
    if (!cur) return '';
    var list = store.getBookmarks(cur.id);
    if (!list.length) {
      return '<span class="bm__empty">暂无书签，按 <kbd class="kbd">B</kbd> 或点右侧添加</span>';
    }
    return list.map(function (bm) {
      return '<span class="bm__item">' +
        '<button class="bm__jump" type="button" data-act="bm-jump" data-t="' + bm.t + '">' +
          DR.icon('bookmark', 'ic--sm') + '<span class="num">' + ui.fmtTime(bm.t) + '</span>' +
        '</button>' +
        '<button class="bm__del" type="button" data-act="bm-del" data-bm-id="' + ui.esc(bm.id) + '" aria-label="删除书签">' + DR.icon('close', 'ic--sm') + '</button>' +
      '</span>';
    }).join('');
  }

  function renderBookmarkPanel() {
    var listEl = document.getElementById('bm-list');
    if (listEl) listEl.innerHTML = bookmarksHTML();
  }

  /* ── 移动端触摸手势（仅 touch 事件，不影响桌面鼠标） ──────── */

  function isGestureExcluded(target) {
    return !!(target && target.closest && target.closest('.ctl, .bigplay, .upnext, .stage__error, .menu__pop'));
  }

  function bindTouchGestures() {
    stage.addEventListener('touchstart', function (e) {
      if (!cur || !cur.ok || e.touches.length !== 1 || isGestureExcluded(e.target)) {
        cancelTouchGesture();
        return;
      }
      var t = e.touches[0];
      var r = stage.getBoundingClientRect();
      touch.active = true;
      touch.id = t.identifier;
      touch.startX = t.clientX - r.left;
      touch.startY = t.clientY - r.top;
      touch.startTime = performance.now();
      touch.startVol = video.muted ? 0 : video.volume;
      touch.startBright = brightness;
      touch.mode = '';
      touch.moved = false;
      clearTimeout(touch.longTimer);
      touch.longTimer = setTimeout(function () {
        if (!touch.active || touch.moved || video.paused || !cur || !cur.ok) return;
        touch.mode = 'boost';
        suppressContextUntil = performance.now() + 800;
        startBoost();
      }, HOLD_MS);
    }, { passive: true });

    stage.addEventListener('touchmove', function (e) {
      if (!touch.active) return;
      var t = findTouch(e.touches, touch.id);
      if (!t) return;
      var r = stage.getBoundingClientRect();
      var x = t.clientX - r.left;
      var y = t.clientY - r.top;
      var dx = x - touch.startX;
      var dy = y - touch.startY;

      if (!touch.moved && (Math.abs(dx) > 10 || Math.abs(dy) > 10)) {
        touch.moved = true;
        clearTimeout(touch.longTimer);
      }

      if (touch.mode === 'boost') {
        e.preventDefault();
        return;
      }

      if (!touch.mode && Math.abs(dy) > 14 && Math.abs(dy) > Math.abs(dx) * 1.2) {
        touch.mode = touch.startX < r.width / 2 ? 'bright' : 'vol';
      }

      if (touch.mode === 'bright') {
        e.preventDefault();
        brightness = ui.clamp(touch.startBright - dy / Math.max(120, r.height * 0.75), 0.3, 1.2);
        stage.style.setProperty('--v-bright', brightness.toFixed(2));
        showStickyOsd('sun', '亮度 ' + Math.round(brightness * 100) + '%');
      } else if (touch.mode === 'vol') {
        e.preventDefault();
        var nextVol = ui.clamp(touch.startVol - dy / Math.max(120, r.height * 0.75), 0, 1);
        setVolume(nextVol);
        showStickyOsd(nextVol === 0 ? 'volume-mute' : 'volume', '音量 ' + Math.round(nextVol * 100) + '%');
      }
    }, { passive: false });

    stage.addEventListener('touchend', function (e) {
      if (!touch.active) return;
      var wasMode = touch.mode;
      var wasMoved = touch.moved;
      var startX = touch.startX;
      var r = stage.getBoundingClientRect();
      var endedAt = performance.now();
      var heldMs = endedAt - touch.startTime;

      cancelTouchGesture();

      if (wasMode === 'boost' || wasMode === 'vol' || wasMode === 'bright') {
        suppressClickUntil = endedAt + 400;
        if (wasMode === 'boost') suppressContextUntil = endedAt + 400;
        clearTimeout(osdTimer);
        osdTimer = setTimeout(function () { els.osd.classList.remove('is-on'); }, 520);
        return;
      }

      if (!wasMoved && heldMs < HOLD_MS) {
        if (menuOpen()) {
          suppressClickUntil = endedAt + 400;
          closeMenus();
          poke();
          return;
        }
        var zone = startX < r.width / 3 ? 'left' : (startX > (r.width * 2) / 3 ? 'right' : 'mid');
        if (zone !== 'mid' && touch.lastTapZone === zone && (endedAt - touch.lastTapAt) < 300) {
          clearTimeout(tapTimer);
          tapTimer = 0;
          e.preventDefault();
          suppressClickUntil = endedAt + 400;
          touch.lastTapAt = 0;
          touch.lastTapZone = '';
          seekBy(zone === 'left' ? -10 : 10);
          return;
        }
        touch.lastTapAt = endedAt;
        touch.lastTapZone = zone;
        suppressClickUntil = endedAt + 400;
        clearTimeout(tapTimer);
        if (zone === 'mid') {
          tapTimer = 0;
          toggleUi();
        } else {
          tapTimer = setTimeout(function () {
            tapTimer = 0;
            toggleUi();
          }, 250);
        }
      } else if (!wasMoved) {
        suppressClickUntil = endedAt + 400;
      }
    }, { passive: false });

    stage.addEventListener('touchcancel', function () {
      if (touch.active) {
        cancelTouchGesture();
        els.osd.classList.remove('is-on');
      }
    }, { passive: true });
  }

  function clearSelection() {
    try {
      var sel = window.getSelection && window.getSelection();
      if (sel && !sel.isCollapsed && sel.removeAllRanges) sel.removeAllRanges();
    } catch (err) { /* 忽略 */ }
  }

  function startBoost() {
    if (!cur || !cur.ok || video.paused || boosted) return;
    boosted = true;
    boostRateBackup = video.playbackRate || 1;
    clearSelection();
    video.playbackRate = 2;
    stage.classList.add('is-speed-boost');
    showStickyOsd('forward', '2× 倍速');
  }

  function stopBoost() {
    if (!boosted) return;
    boosted = false;
    stage.classList.remove('is-speed-boost');
    if (video) video.playbackRate = boostRateBackup || store.getPref('rate') || 1;
    syncRateUI();
  }

  function endMouseHold(e) {
    if (!mouse.active || (e && e.pointerId !== undefined && mouse.id !== e.pointerId)) return;
    var wasBoost = mouse.mode === 'boost';
    var endedAt = performance.now();
    clearMouseHold();
    if (wasBoost) {
      suppressClickUntil = endedAt + 400;
      clearTimeout(osdTimer);
      osdTimer = setTimeout(function () { els.osd.classList.remove('is-on'); }, 520);
    }
  }

  function clearMouseHold() {
    clearTimeout(mouse.longTimer);
    mouse.longTimer = 0;
    if (mouse.mode === 'boost') {
      mouse.mode = '';
      stopBoost();
      els.osd.classList.remove('is-on');
    }
    mouse.active = false;
    mouse.id = null;
    mouse.mode = '';
    mouse.moved = false;
  }

  function findTouch(list, id) {
    for (var i = 0; i < list.length; i++) {
      if (list[i].identifier === id) return list[i];
    }
    return null;
  }

  function cancelTouchGesture() {
    clearTimeout(touch.longTimer);
    touch.longTimer = 0;
    if (touch.mode === 'boost') {
      touch.mode = '';
      stopBoost();
      els.osd.classList.remove('is-on');
    }
    touch.active = false;
    touch.id = null;
    touch.mode = '';
    touch.moved = false;
  }

  function cancelAllGestures() {
    clearTimeout(tapTimer);
    tapTimer = 0;
    cancelTouchGesture();
    clearMouseHold();
  }

  function showStickyOsd(icon, text) {
    els.osd.innerHTML = DR.icon(icon) + '<span>' + ui.esc(text) + '</span>';
    els.osd.classList.add('is-on');
    clearTimeout(osdTimer);
  }

  function toggleFs() {
    if (document.fullscreenElement) { document.exitFullscreen(); return; }
    if (stage.requestFullscreen) stage.requestFullscreen().catch(function () { /* 忽略 */ });
    else if (video.webkitEnterFullscreen) video.webkitEnterFullscreen();
  }

  function togglePip() {
    if (!document.pictureInPictureEnabled) { ui.toast('当前浏览器不支持画中画'); return; }
    if (document.pictureInPictureElement) { document.exitPictureInPicture(); return; }
    video.requestPictureInPicture().catch(function () { ui.toast('画中画启动失败'); });
  }

  function syncPip() {
    els['c-pip'].setAttribute('aria-pressed', document.pictureInPictureElement === video ? 'true' : 'false');
  }

  function toggleTheater() {
    var on = !store.getPref('theater');
    store.setPref('theater', on);
    applyTheater();
    osd('theater', on ? '剧场模式' : '标准视图');
  }

  function applyTheater() {
    var on = !!store.getPref('theater');
    els.player.classList.toggle('is-theater', on);
    els['c-theater'].setAttribute('aria-pressed', on ? 'true' : 'false');
  }

  function toggleAutoNext() {
    var on = !store.getPref('autoNext');
    store.setPref('autoNext', on);
    var box = document.getElementById('autonext');
    if (box) box.checked = on;
    ui.toast(on ? '自动连播已开启' : '自动连播已关闭', { icon: 'next' });
  }

  function goNeighbor(dir) {
    var t = dir < 0 ? nb.prev : nb.next;
    if (!t) { ui.toast(dir < 0 ? '已经是第一集' : '已经是最后一集'); return; }
    DR.go('v/' + encodeURIComponent(t.id));
  }

  /* ── 进度条 ──────────────────────────────────────────────── */

  function setProgressUI(frac, t, d) {
    frac = ui.clamp(frac || 0, 0, 1);
    els.pbar.style.setProperty('--p', (frac * 100).toFixed(3) + '%');
    var sec = Math.floor(t || 0);
    if (sec !== lastSec) {
      lastSec = sec;
      els['t-cur'].textContent = ui.fmtTime(t);
      els['t-dur'].textContent = ui.fmtTime(d);
      els.pbar.setAttribute('aria-valuenow', Math.round(frac * 100));
      els.pbar.setAttribute('aria-valuetext', ui.fmtTime(t) + ' / ' + ui.fmtTime(d));
    }
  }

  function updateUI() {
    var d = duration(), t = video.currentTime || 0;
    setProgressUI(d ? t / d : 0, t, d);
  }

  function updateBuffer() {
    var d = duration();
    if (!d) return;
    var b = video.buffered, t = video.currentTime || 0, end = 0;
    for (var i = 0; i < b.length; i++) {
      var s = b.start(i), e = b.end(i);
      if (t >= s - 0.5 && t <= e + 0.5) { end = e; break; }
      if (e > end) end = e;
    }
    els.pbuf.style.width = ((end / d) * 100).toFixed(2) + '%';
  }

  function timeAt(e) {
    var r = els.pbar.getBoundingClientRect();
    return ui.clamp((e.clientX - r.left) / r.width, 0, 1) * duration();
  }

  function showTip(e, t) {
    var r = els.pbar.getBoundingClientRect();
    var tw = els.ptip.offsetWidth || 186;
    els.ptip.style.setProperty('--tx', Math.round(ui.clamp(e.clientX - r.left - tw / 2, -6, r.width - tw + 6)) + 'px');
    els.ptime.textContent = ui.fmtTime(t);
    if (cur && cur.sprite) {
      els.ptip.classList.remove('no-shot');
      var d = duration();
      ui.spriteFrame(els.pshot, cur, ui.frameAt(cur, d ? t / d : 0));
    } else {
      els.ptip.classList.add('no-shot');
    }
  }

  function dragSeek(e) {
    if (!drag) return;
    var d = duration();
    if (!d) return;
    var t = timeAt(e);
    drag.t = t;
    showTip(e, t);
    setProgressUI(t / d, t, d);
    pendingSeek = t;
    if (!seekRaf) {
      seekRaf = requestAnimationFrame(function () {
        seekRaf = 0;
        if (pendingSeek != null && drag) { video.currentTime = pendingSeek; pendingSeek = null; }
      });
    }
  }

  function endDrag(e) {
    if (!drag) return;
    var d = drag;
    drag = null;
    els.pbar.classList.remove('is-drag');
    try { els.pbar.releasePointerCapture(e.pointerId); } catch (err) { /* 忽略 */ }
    video.currentTime = d.t;
    if (d.wasPlaying) play();
    persist(true);
    updateUI();
    poke();
  }

  /* ── 进度记忆 ────────────────────────────────────────────── */

  function maybeSave() {
    if (performance.now() - lastSave < 1000) return;
    lastSave = performance.now();
    persist(false);
  }

  function persist(force) {
    if (!cur || !cur.ok || video.readyState < 1) return;
    var d = duration();
    if (!d) return;
    var t = video.ended ? d : (video.currentTime || 0);
    store.setProgress(cur.id, t, d);
    var now = performance.now();
    if (force || now - lastHist > 4000) {
      lastHist = now;
      store.pushHistory(cur.id, t);
    }
  }

  /* ── 连播 ────────────────────────────────────────────────── */

  function setUpNext(next, manual) {
    els.upnext.classList.toggle('is-manual', !!manual);
    els.upnext.classList.add('is-on');
    els['up-cover'].setAttribute('href', '#/v/' + encodeURIComponent(next.id));
    els['up-img'].src = ui.safeUrl(next.poster);
    els['up-img'].alt = '';
    els['up-title'].textContent = next.title;
    els['up-kicker'].textContent = manual ? '下一集' : '即将播放';
    els['up-cancel'].hidden = !!manual;
  }

  function ring(frac) {
    els['up-ring'].style.strokeDashoffset = (RING * (1 - ui.clamp(frac, 0, 1))).toFixed(2);
  }

  function startCountdown(next) {
    clearCountdown();
    setUpNext(next, false);
    var total = 5, left = total;
    ring(1);
    els['up-kicker'].textContent = '即将播放 · ' + Math.ceil(left) + ' 秒';
    countTimer = setInterval(function () {
      left -= 0.1;
      if (left <= 0) {
        clearCountdown(true);
        DR.go('v/' + encodeURIComponent(next.id));
        return;
      }
      ring(left / total);
      els['up-kicker'].textContent = '即将播放 · ' + Math.ceil(left) + ' 秒';
    }, 100);
  }

  function showManualNext(next) { setUpNext(next, true); }

  function clearCountdown(keepVisible) {
    clearInterval(countTimer);
    countTimer = 0;
    if (!keepVisible) els.upnext.classList.remove('is-on');
  }

  /* ── 界面反馈 ────────────────────────────────────────────── */

  function setIcon(el, name) {
    if (el.dataset.ic === name) return;
    el.dataset.ic = name;
    el.innerHTML = DR.icon(name);
    el.classList.remove('is-swap');
    void el.offsetWidth;
    el.classList.add('is-swap');
  }

  function setPlayIcon(playing) {
    setIcon(els['c-play'], playing ? 'pause' : 'play');
    els['c-play'].setAttribute('aria-label', playing ? '暂停' : '播放');
  }

  function setBigIcon() {
    els.bigplay.innerHTML = DR.icon(stage.classList.contains('is-ended') ? 'replay' : 'play');
    els.bigplay.setAttribute('aria-label', stage.classList.contains('is-ended') ? '重播' : '播放');
  }

  function pulse(icon) {
    els.pulse.innerHTML = DR.icon(icon);
    els.pulse.classList.remove('is-on');
    void els.pulse.offsetWidth;
    els.pulse.classList.add('is-on');
  }

  function osd(icon, text) {
    els.osd.innerHTML = DR.icon(icon) + '<span>' + ui.esc(text) + '</span>';
    els.osd.classList.add('is-on');
    clearTimeout(osdTimer);
    osdTimer = setTimeout(function () { els.osd.classList.remove('is-on'); }, 900);
  }

  /** 有操作时显示控件；播放中静止 2.8 秒后自动隐藏 */
  function poke() {
    hidePoint = null;
    stage.classList.add('show-ui');
    clearTimeout(idleTimer);
    if (video.paused || drag || menuOpen()) return;
    idleTimer = setTimeout(function () {
      if (video.paused || drag || menuOpen()) return;
      stage.classList.remove('show-ui');
    }, 2800);
  }

  function hideUi() {
    if (drag || menuOpen()) return;
    clearTimeout(idleTimer);
    idleTimer = 0;
    stage.classList.remove('show-ui');
    suppressMoveUntil = performance.now() + 260;
    hidePoint = lastMousePos ? { x: lastMousePos.x, y: lastMousePos.y } : null;
  }

  function toggleUi() {
    if (!cur || !cur.ok) return;
    if (stage.classList.contains('show-ui')) hideUi();
    else poke();
  }

  /* ── 环境光 ──────────────────────────────────────────────── */

  function drawAmb() {
    if (!video.videoWidth || video.readyState < 2) return;
    try {
      els.amb.getContext('2d').drawImage(video, 0, 0, els.amb.width, els.amb.height);
      wrap.classList.add('has-amb');
    } catch (e) { /* 忽略 */ }
  }

  function startAmb() { stopAmb(); ambTimer = setInterval(drawAmb, 140); }
  function stopAmb() { clearInterval(ambTimer); ambTimer = 0; }

  /* ── 错误态 ──────────────────────────────────────────────── */

  function showError(kind, detail) {
    stage.classList.add('has-error');
    stage.classList.remove('is-loading');
    wrap.classList.remove('has-amb');
    var title = kind === 'notfound' ? '找不到这个视频' : '无法播放这个视频';
    var text = kind === 'notfound'
      ? '它可能已经从文件夹里移走。回到首页刷新一下即可。'
      : (detail || '文件可能尚未下载完成，或编码不受浏览器支持。');
    els['stage-error'].innerHTML =
      DR.icon('alert', 'ic--xl') +
      '<h3>' + title + '</h3><p>' + ui.esc(text) + '</p>' +
      '<div class="row">' +
        '<button class="btn btn--primary" type="button" data-act="retry">' + DR.icon('refresh') + '重试</button>' +
        '<button class="btn btn--ghost" type="button" data-act="back">' + DR.icon('arrow-left') + '返回视频库</button>' +
      '</div>';
  }

  function hideError() {
    stage.classList.remove('has-error');
    els['stage-error'].innerHTML = '';
  }

  /* ── 信息区 / 侧栏 / 推荐 ────────────────────────────────── */

  function renderInfo() {
    var v = cur;
    if (!v) return;
    var p = store.getProgress(v.id);
    var done = !!(p && p.done);
    var fav = store.isFav(v.id);
    var idx = nb.index >= 0 ? nb.index + 1 : '—';

    var specs = '';
    if (v.ok) {
      specs += '<span class="spec"><span>时长</span><b>' + ui.fmtTime(v.duration) + '</b></span>';
      if (v.width) specs += '<span class="spec"><span>画质</span><b>' + v.width + '×' + v.height + (ui.fmtQuality(v.width, v.height) ? ' · ' + ui.fmtQuality(v.width, v.height) : '') + '</b></span>';
      if (v.vcodec) {
        specs += '<span class="spec"><span>编码</span><b>' + ui.esc(v.vcodec.toUpperCase()) +
          (v.fps ? ' · ' + Math.round(v.fps) + ' fps' : '') + (v.bitrate ? ' · ' + ui.fmtBitrate(v.bitrate) : '') + '</b></span>';
      }
      if (v.browserCompatible === false) {
        specs += '<span class="spec spec--warn" title="此视频编码在部分浏览器可能无法直接播放，若黑屏可复制直链或用本地播放器打开"><span>兼容</span><b>' +
          ui.esc((v.vcodec ? v.vcodec.toUpperCase() + ' · ' : '') + '兼容性提示') + '</b></span>';
      }
    }
    specs += '<span class="spec"><span>体积</span><b>' + ui.fmtSize(v.size) + '</b></span>';
    if (v.mtime) specs += '<span class="spec"><span>添加于</span><b>' + ui.fmtDateTime(v.mtime) + '</b></span>';

    els.pinfo.innerHTML =
      '<div class="pinfo__head">' +
        '<div class="pinfo__titles">' +
          '<div class="pinfo__kicker">' +
            '<span class="src"><i class="dot" style="--c:' + v.srcColor + '"></i>' + ui.esc(v.srcName) + '</span>' +
            '<span>第 <span class="num">' + idx + '</span> / <span class="num">' + nb.total + '</span> 个</span>' +
            (p && !done && p.t > 5 ? '<span class="num" style="color:var(--brand-300)">上次看到 ' + ui.fmtTime(p.t) + '</span>' : '') +
          '</div>' +
          '<h1 class="pinfo__title">' + ui.esc(v.title) + '</h1>' +
          (v.summary ? '<p class="pinfo__summary">' + ui.esc(v.summary) + '</p>' : '') +
          (v.tags && v.tags.length ? '<div class="pinfo__tags">' + v.tags.map(function (t) { return '<span class="ptag">#' + ui.esc(t) + '</span>'; }).join('') + '</div>' : '') +
        '</div>' +
        '<div class="pinfo__actions">' +
          '<button class="btn" type="button" data-act="fav" aria-pressed="' + (fav ? 'true' : 'false') + '" data-tip="收藏 / 取消收藏" data-key="S">' + DR.icon('heart') + '<span>' + (fav ? '已收藏' : '收藏') + '</span></button>' +
          '<button class="btn" type="button" data-act="done" aria-pressed="' + (done ? 'true' : 'false') + '" data-tip="标记已看完 / 取消">' + DR.icon('check') + '<span>' + (done ? '已看完' : '标记已看完') + '</span></button>' +
          (p ? '<button class="btn btn--icon" type="button" data-act="reset" aria-label="清除播放进度" data-tip="清除播放进度">' + DR.icon('refresh') + '</button>' : '') +
          '<button class="btn btn--icon" type="button" data-act="copy" aria-label="复制直链" data-tip="复制直链">' + DR.icon('link') + '</button>' +
          '<a class="btn btn--icon" href="' + ui.esc(ui.safeUrl(v.url)) + '" target="_blank" rel="noopener" aria-label="在新标签页打开原文件" data-tip="在新标签页打开原文件">' + DR.icon('external') + '</a>' +
        '</div>' +
      '</div>' +
      '<div class="bm-strip glass glass--thin">' +
        '<div class="bm-strip__loop" id="loop-bar">' + loopControlsHTML() + '</div>' +
        '<span class="bm-strip__sep" aria-hidden="true"></span>' +
        '<div class="bm-strip__list" id="bm-list">' + bookmarksHTML() + '</div>' +
        '<button class="chip chip--xs bm-strip__add" type="button" data-act="bm-add" data-tip="添加精彩书签" data-key="B">' + DR.icon('bookmark', 'ic--sm') + '加书签</button>' +
      '</div>' +
      '<div class="specs">' + specs + '</div>' +
      '<div class="pinfo__file" title="文件路径">' + ui.esc(v.rel) + '</div>';
  }

  function renderSide() {
    var v = cur;
    if (!v) return;
    var next = nb.next, prev = nb.prev;

    els.side.innerHTML =
      '<div class="side__card glass">' +
        '<div class="side__head">' +
          '<span class="side__kicker">接下来播放</span>' +
          '<label class="switch"><input type="checkbox" id="autonext"' + (store.getPref('autoNext') ? ' checked' : '') + '><i></i><span>自动连播</span></label>' +
        '</div>' +
        (next
          ? '<a class="nextcard" href="#/v/' + ui.esc(encodeURIComponent(next.id)) + '">' +
              '<span class="nextcard__cover">' + (ui.safeUrl(next.poster) ? '<img loading="lazy" decoding="async" src="' + ui.esc(ui.safeUrl(next.poster)) + '" alt="">' : '') + '</span>' +
              '<span class="nextcard__body"><span class="nextcard__title">' + ui.esc(next.title) + '</span>' +
                '<span class="nextcard__meta">' + ui.fmtTime(next.duration) + ' · ' + ui.fmtSize(next.size) + '</span></span>' +
            '</a>'
          : '<p class="nextcard__empty">这已经是最后一集了</p>') +
        '<div class="side__nav">' +
          '<button class="btn btn--sm btn--ghost" type="button" data-act="prev"' + (prev ? '' : ' disabled') + '>' + DR.icon('prev', 'ic--sm') + '上一集</button>' +
          '<button class="btn btn--sm" type="button" data-act="next"' + (next ? '' : ' disabled') + '>下一集' + DR.icon('next', 'ic--sm') + '</button>' +
        '</div>' +
      '</div>' +
      '<div class="side__list glass">' +
        '<div class="side__head">' +
          '<span class="side__kicker">' + ui.esc(v.srcName) + ' · ' + playlist.length + ' 个视频</span>' +
          '<button class="chip chip--xs" type="button" data-act="unseen" aria-pressed="' + (onlyUnseen ? 'true' : 'false') + '">只看未看</button>' +
        '</div>' +
        '<div class="plist" id="plist">' + playlistHTML() + '</div>' +
      '</div>';

    var pl = document.getElementById('plist');
    var c = pl && pl.querySelector('.is-current');
    if (pl && c) pl.scrollTop = Math.max(0, c.offsetTop - 24);
  }

  function playlistHTML() {
    var rows = playlist.filter(function (x) {
      if (!onlyUnseen) return true;
      var p = store.getProgress(x.id);
      return !(p && p.done);
    });
    if (!rows.length) return '<p class="plist__empty">没有未看的视频了</p>';

    return rows.map(function (x) {
      var p = store.getProgress(x.id);
      var pct = p && p.d ? Math.min(100, (p.t / p.d) * 100) : 0;
      var done = !!(p && p.done);
      var isCur = cur && x.id === cur.id;
      var status;
      if (isCur) status = '<span class="plist__now"><i></i>正在播放</span>';
      else if (done) status = '<span class="is-accent">已看完</span>';
      else if (pct > 0) status = '<span class="is-brand">已看 ' + Math.round(pct) + '%</span>';
      else status = '<span>未看</span>';

      return '<a class="plist__item' + (isCur ? ' is-current' : '') + '" href="#/v/' + ui.esc(encodeURIComponent(x.id)) + '"' + (isCur ? ' aria-current="true"' : '') + '>' +
        '<span class="plist__cover">' +
          (ui.safeUrl(x.poster) ? '<img loading="lazy" decoding="async" src="' + ui.esc(ui.safeUrl(x.poster)) + '" alt="">' : '') +
          '<span class="plist__dur">' + (x.ok ? ui.fmtTime(x.duration) : '无法读取') + '</span>' +
          (pct > 0 ? '<span class="card__bar"><i style="--p:' + pct.toFixed(1) + '%"></i></span>' : '') +
        '</span>' +
        '<span class="plist__meta">' +
          '<span class="plist__title">' + ui.esc(x.title) + '</span>' +
          '<span class="plist__sub">' + status + '<span class="num">' + ui.fmtSize(x.size) + '</span></span>' +
        '</span>' +
      '</a>';
    }).join('');
  }

  function refreshPlaylist() {
    var pl = document.getElementById('plist');
    if (pl) pl.innerHTML = playlistHTML();
  }

  function renderRail() {
    if (!cur) return;
    var pool = data.videos.filter(function (x) { return x.ok && x.id !== cur.id && !store.getProgress(x.id); });
    var picks = data.shuffle(pool).slice(0, 5);
    if (!picks.length) { els.rail.innerHTML = ''; return; }
    els.rail.innerHTML =
      '<div class="sec-head"><div><h2 class="sec-head__title">随便看看</h2><p class="sec-head__sub">还没看过的视频</p></div>' +
      '<button class="chip" type="button" data-act="reroll">' + DR.icon('sparkle', 'ic--sm') + '换一批</button></div>' +
      '<div class="grid">' + picks.map(function (x, i) { return DR.home.cardHTML(x, i, {}); }).join('') + '</div>';
  }

  /* ── 信息区动作 ──────────────────────────────────────────── */

  function toggleFav(btn) {
    if (!cur) return;
    var on = store.toggleFav(cur.id);
    if (btn && btn.classList.contains('btn')) {
      btn.setAttribute('aria-pressed', on ? 'true' : 'false');
      var label = btn.querySelector('span');
      if (label) label.textContent = on ? '已收藏' : '收藏';
      btn.classList.remove('is-pop');
      void btn.offsetWidth;
      btn.classList.add('is-pop');
    } else if (btn) {
      btn.classList.toggle('is-on', on);
      btn.setAttribute('aria-pressed', on ? 'true' : 'false');
    }
    ui.toast(on ? '已加入收藏' : '已取消收藏', { icon: 'heart' });
  }

  function markDone() {
    if (!cur) return;
    var p = store.getProgress(cur.id);
    if (p && p.done) {
      store.clearProgress(cur.id);
      ui.toast('已取消“已看完”标记', { icon: 'check' });
    } else {
      store.markDone(cur.id, duration());
      ui.toast('已标记为看完', { icon: 'check' });
    }
    renderInfo();
    refreshPlaylist();
  }

  function clearProgress() {
    if (!cur) return;
    store.clearProgress(cur.id);
    ui.toast('播放进度已清除', { icon: 'refresh' });
    renderInfo();
    refreshPlaylist();
  }

  function copyLink() {
    if (!cur) return;
    ui.copy(new URL(cur.url, location.href).href).then(function (ok) {
      ui.toast(ok ? '直链已复制到剪贴板' : '复制失败', { icon: 'link' });
    });
  }

  /* ── 系统媒体键 ──────────────────────────────────────────── */

  function updateMediaSession() {
    if (!('mediaSession' in navigator) || !cur || !window.MediaMetadata) return;
    try {
      navigator.mediaSession.metadata = new MediaMetadata({
        title: cur.title,
        artist: cur.srcName,
        album: (data.libraryName || '拿我纸来') + ' · 本地视频库'
      });
      navigator.mediaSession.setActionHandler('play', function () { play(); });
      navigator.mediaSession.setActionHandler('pause', function () { video.pause(); });
      navigator.mediaSession.setActionHandler('previoustrack', function () { goNeighbor(-1); });
      navigator.mediaSession.setActionHandler('nexttrack', function () { goNeighbor(1); });
      navigator.mediaSession.setActionHandler('seekbackward', function () { seekBy(-10); });
      navigator.mediaSession.setActionHandler('seekforward', function () { seekBy(10); });
    } catch (e) { /* 部分浏览器不支持全部动作 */ }
  }

  /* ── 键盘快捷键（由 main.js 转发） ───────────────────────── */

  player.key = function (e) {
    if (!cur) return false;
    poke();
    var k = e.key;
    switch (k) {
      case ' ': case 'k': case 'K': toggle(); return true;
      case 'ArrowLeft': seekBy(e.shiftKey ? -10 : -5); return true;
      case 'ArrowRight': seekBy(e.shiftKey ? 10 : 5); return true;
      case 'ArrowUp': setVolume(video.volume + 0.05); osd('volume', Math.round(video.volume * 100) + '%'); return true;
      case 'ArrowDown': setVolume(video.volume - 0.05); osd(video.volume === 0 ? 'volume-mute' : 'volume', Math.round(video.volume * 100) + '%'); return true;
      case 'm': case 'M': toggleMute(); return true;
      case 'f': case 'F': toggleFs(); return true;
      case 't': case 'T': toggleTheater(); return true;
      case 'i': case 'I': togglePip(); return true;
      case 'n': case 'N': goNeighbor(e.shiftKey ? -1 : 1); return true;
      case 'PageDown': goNeighbor(1); return true;
      case 'PageUp': goNeighbor(-1); return true;
      case 's': case 'S':
        toggleFav(els.pinfo.querySelector('[data-act="fav"]'));
        return true;
      case 'a': case 'A': toggleAutoNext(); return true;
      case '[': setLoopA(); return true;
      case ']': setLoopB(); return true;
      case '\\': clearLoop(); return true;
      case 'b': case 'B': addBookmark(); return true;
      case '-': case '_': stepRate(-1); return true;
      case '=': case '+': stepRate(1); return true;
      case ',': frameStep(-1); return true;
      case '.': frameStep(1); return true;
      case 'Home': seekTo(0); osd('back', '开头'); return true;
      case 'End': seekTo(duration()); osd('forward', '结尾'); return true;
      case 'Escape':
        if (countTimer) { clearCountdown(); return true; }
        return false;
    }
    if (/^[0-9]$/.test(k)) {
      seekTo(duration() * (+k) / 10);
      osd('forward', (+k) * 10 + '%');
      return true;
    }
    return false;
  };
})();
