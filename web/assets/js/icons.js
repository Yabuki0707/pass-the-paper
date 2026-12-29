/* ==========================================================================
   拿我纸来 NWZL — 图标
   一套手绘的 24 网格线性图标，内联为 SVG sprite，不依赖任何外网资源。
   ========================================================================== */
(function () {
  'use strict';

  var DR = window.DR = window.DR || {};

  var P = {
    play: '<path d="M8 5.1v13.8a1 1 0 0 0 1.53.85l11-6.9a1 1 0 0 0 0-1.7l-11-6.9A1 1 0 0 0 8 5.1Z" fill="currentColor" stroke="none"/>',
    pause: '<rect x="6" y="4.5" width="4.4" height="15" rx="1.3" fill="currentColor" stroke="none"/><rect x="13.6" y="4.5" width="4.4" height="15" rx="1.3" fill="currentColor" stroke="none"/>',
    next: '<path d="M5.5 6.2v11.6a.9.9 0 0 0 1.37.77l9.1-5.8a.9.9 0 0 0 0-1.54l-9.1-5.8a.9.9 0 0 0-1.37.77Z" fill="currentColor" stroke="none"/><rect x="17" y="5" width="2.4" height="14" rx="1.2" fill="currentColor" stroke="none"/>',
    prev: '<path d="M18.5 6.2v11.6a.9.9 0 0 1-1.37.77l-9.1-5.8a.9.9 0 0 1 0-1.54l9.1-5.8a.9.9 0 0 1 1.37.77Z" fill="currentColor" stroke="none"/><rect x="4.6" y="5" width="2.4" height="14" rx="1.2" fill="currentColor" stroke="none"/>',
    replay: '<path d="M5.5 12a6.5 6.5 0 1 0 2.1-4.8"/><path d="M5.2 4.6v3.6h3.6"/>',
    forward: '<path d="M3.5 7.2v9.6a.7.7 0 0 0 1.07.6l7.6-4.8a.7.7 0 0 0 0-1.2l-7.6-4.8a.7.7 0 0 0-1.07.6Z" fill="currentColor" stroke="none"/><path d="M11.5 7.2v9.6a.7.7 0 0 0 1.07.6l7.6-4.8a.7.7 0 0 0 0-1.2l-7.6-4.8a.7.7 0 0 0-1.07.6Z" fill="currentColor" stroke="none"/>',
    back: '<path d="M20.5 7.2v9.6a.7.7 0 0 1-1.07.6l-7.6-4.8a.7.7 0 0 1 0-1.2l7.6-4.8a.7.7 0 0 1 1.07.6Z" fill="currentColor" stroke="none"/><path d="M12.5 7.2v9.6a.7.7 0 0 1-1.07.6l-7.6-4.8a.7.7 0 0 1 0-1.2l7.6-4.8a.7.7 0 0 1 1.07.6Z" fill="currentColor" stroke="none"/>',
    volume: '<path d="M3.8 9.6v4.8h3l4.1 3.5a.55.55 0 0 0 .9-.42V6.52a.55.55 0 0 0-.9-.42L6.8 9.6h-3Z" fill="currentColor" stroke="none"/><path d="M15.2 9.2a4 4 0 0 1 0 5.6"/><path d="M17.8 6.6a7.7 7.7 0 0 1 0 10.8"/>',
    'volume-low': '<path d="M3.8 9.6v4.8h3l4.1 3.5a.55.55 0 0 0 .9-.42V6.52a.55.55 0 0 0-.9-.42L6.8 9.6h-3Z" fill="currentColor" stroke="none"/><path d="M15.2 9.2a4 4 0 0 1 0 5.6"/>',
    'volume-mute': '<path d="M3.8 9.6v4.8h3l4.1 3.5a.55.55 0 0 0 .9-.42V6.52a.55.55 0 0 0-.9-.42L6.8 9.6h-3Z" fill="currentColor" stroke="none"/><path d="m15.5 9.5 5 5M20.5 9.5l-5 5"/>',
    fullscreen: '<path d="M4 9V5.6A1.6 1.6 0 0 1 5.6 4H9M15 4h3.4A1.6 1.6 0 0 1 20 5.6V9M20 15v3.4a1.6 1.6 0 0 1-1.6 1.6H15M9 20H5.6A1.6 1.6 0 0 1 4 18.4V15"/>',
    'fullscreen-exit': '<path d="M9.5 4v3.9A1.6 1.6 0 0 1 7.9 9.5H4M20 9.5h-3.9a1.6 1.6 0 0 1-1.6-1.6V4M14.5 20v-3.9a1.6 1.6 0 0 1 1.6-1.6H20M4 14.5h3.9a1.6 1.6 0 0 1 1.6 1.6V20"/>',
    pip: '<rect x="3" y="5" width="18" height="14" rx="2.6"/><rect x="11.5" y="10.5" width="7" height="5.5" rx="1.3" fill="currentColor" stroke="none"/>',
    theater: '<rect x="2.5" y="6.5" width="19" height="11" rx="2.2"/><path d="M6.5 10h11M6.5 14h6"/>',
    heart: '<path d="M12 20.3s-7.6-4.6-7.6-10.2A4.35 4.35 0 0 1 12 7.4a4.35 4.35 0 0 1 7.6 2.7c0 5.6-7.6 10.2-7.6 10.2Z"/>',
    history: '<path d="M3.6 12a8.4 8.4 0 1 0 2.6-6.1"/><path d="M3.4 4.6v4h4"/><path d="M12 7.6V12l3 1.9"/>',
    search: '<circle cx="11" cy="11" r="6.6"/><path d="m16 16 4.4 4.4"/>',
    shuffle: '<path d="M3.5 7h2.6c1.5 0 2.9.8 3.7 2l4.4 6c.8 1.2 2.2 2 3.7 2h2.6M3.5 17h2.6c1.4 0 2.8-.7 3.6-1.8M14 9.2c.8-1.3 2.2-2.2 3.8-2.2h2.7"/><path d="m18.3 4.4 2.8 2.6-2.8 2.6M18.3 14.4l2.8 2.6-2.8 2.6"/>',
    keyboard: '<rect x="2.6" y="5.8" width="18.8" height="12.4" rx="2.6"/><path d="M6.6 9.8h.01M10 9.8h.01M13.4 9.8h.01M16.8 9.8h.01M6.6 13h.01M9.8 13h.01M13 13h.01M16.4 13h.01M8.4 15.8h7.2" stroke-width="1.9"/>',
    eye: '<path d="M2.4 12S6 5.6 12 5.6 21.6 12 21.6 12 18 18.4 12 18.4 2.4 12 2.4 12Z"/><circle cx="12" cy="12" r="2.9"/>',
    'eye-off': '<path d="M4 4l16 16"/><path d="M9.6 5.9a9.4 9.4 0 0 1 2.4-.3c6 0 9.6 6.4 9.6 6.4a17 17 0 0 1-2.8 3.5M6.4 7.8A16.6 16.6 0 0 0 2.4 12s3.6 6.4 9.6 6.4c1.4 0 2.7-.3 3.9-.9"/><path d="M10.2 10.3a2.9 2.9 0 0 0 3.6 3.9"/>',
    check: '<path d="m5 12.6 4.3 4.3L19 7.2"/>',
    close: '<path d="M6.2 6.2l11.6 11.6M17.8 6.2 6.2 17.8"/>',
    'chevron-down': '<path d="m6.5 9.5 5.5 5.5 5.5-5.5"/>',
    'chevron-left': '<path d="m14.5 6.5-5.5 5.5 5.5 5.5"/>',
    'chevron-right': '<path d="m9.5 6.5 5.5 5.5-5.5 5.5"/>',
    'arrow-left': '<path d="M19.5 12H5M11 6l-6 6 6 6"/>',
    film: '<rect x="3.2" y="4.2" width="17.6" height="15.6" rx="2.6"/><path d="M8 4.2v15.6M16 4.2v15.6M3.2 9.4H8M3.2 14.6H8M16 9.4h4.8M16 14.6h4.8"/>',
    trash: '<path d="M4.5 7h15M9.5 7V5.3c0-.7.6-1.3 1.3-1.3h2.4c.7 0 1.3.6 1.3 1.3V7M6.6 7l.8 11.2c.06.8.7 1.5 1.5 1.5h6.2c.8 0 1.44-.7 1.5-1.5L17.4 7"/>',
    link: '<path d="M10.2 13.8a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1.1 1.1M13.8 10.2a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1.1-1.1"/>',
    external: '<path d="M14 4.5h5.5V10M19.3 4.7 11 13M18 13.5v4.1a1.9 1.9 0 0 1-1.9 1.9H6.4a1.9 1.9 0 0 1-1.9-1.9V7.9A1.9 1.9 0 0 1 6.4 6h4.1"/>',
    speed: '<path d="M4.4 17a8.2 8.2 0 1 1 15.2 0"/><path d="m12 13 3.9-4.4"/><circle cx="12" cy="13" r="1.2" fill="currentColor" stroke="none"/>',
    sliders: '<path d="M4 7h8M16 7h4M4 17h4M12 17h8"/><circle cx="14" cy="7" r="2"/><circle cx="10" cy="17" r="2"/>',
    alert: '<path d="M12 4.6 21 19.4H3L12 4.6Z"/><path d="M12 10v4.2M12 17.1h.01"/>',
    refresh: '<path d="M19.6 12a7.6 7.6 0 1 1-2.3-5.4"/><path d="M19.6 4.4v4h-4"/>',
    folder: '<path d="M3.4 7.3c0-1 .8-1.8 1.8-1.8h3.7l2 2.3h7.9c1 0 1.8.8 1.8 1.8v8.2c0 1-.8 1.8-1.8 1.8H5.2c-1 0-1.8-.8-1.8-1.8V7.3Z"/>',
    clock: '<circle cx="12" cy="12" r="8.4"/><path d="M12 7.6V12l3 1.9"/>',
    sort: '<path d="M4.5 7h15M6.8 12h10.4M9.6 17h4.8"/>',
    info: '<circle cx="12" cy="12" r="8.4"/><path d="M12 11v5.2M12 7.9h.01"/>',
    sparkle: '<path d="M12 3.5l1.7 5.1 5.1 1.7-5.1 1.7L12 17.1l-1.7-5.1-5.1-1.7 5.1-1.7L12 3.5ZM18.6 15.4l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8.8-2.2Z"/>',
    image: '<rect x="3.2" y="4.6" width="17.6" height="14.8" rx="2.6"/><circle cx="8.6" cy="9.6" r="1.6"/><path d="m4 17 4.6-4.4a1.6 1.6 0 0 1 2.2 0l3 2.9 1.9-1.8a1.6 1.6 0 0 1 2.2 0L21 17"/>',
    subtitles: '<rect x="3" y="5" width="18" height="14" rx="2.6"/><path d="M7.5 11.2h3.5M13.5 11.2h3M7.5 14.8h6M15.5 14.8h1"/>',
    bookmark: '<path d="M6.5 4.8A1.8 1.8 0 0 1 8.3 3h7.4a1.8 1.8 0 0 1 1.8 1.8V20l-5.5-3.6L6.5 20V4.8Z"/>',
    repeat: '<path d="M4.5 10.2V9a3.5 3.5 0 0 1 3.5-3.5h11.5M16.5 2.5l3 3-3 3"/><path d="M19.5 13.8V15a3.5 3.5 0 0 1-3.5 3.5H4.5M7.5 21.5l-3-3 3-3"/>',
    sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2.8v2.4M12 18.8v2.4M2.8 12h2.4M18.8 12h2.4M5.5 5.5l1.7 1.7M16.8 16.8l1.7 1.7M18.5 5.5l-1.7 1.7M7.2 16.8l-1.7 1.7"/>',
    shield: '<path d="M12 3.5 5 6.5v5.1c0 4.6 3 8.1 7 9.4 4-1.3 7-4.8 7-9.4V6.5l-7-3Z"/>',
    lock: '<rect x="5" y="10.5" width="14" height="9.5" rx="2.2"/><path d="M8.5 10.5V7.8a3.5 3.5 0 0 1 7 0v2.7"/>'
  };

  var sprite = '<svg xmlns="http://www.w3.org/2000/svg" aria-hidden="true" focusable="false" ' +
    'style="position:absolute;width:0;height:0;overflow:hidden">' +
    Object.keys(P).map(function (k) {
      return '<symbol id="i-' + k + '" viewBox="0 0 24 24">' + P[k] + '</symbol>';
    }).join('') + '</svg>';

  DR.mountIcons = function () {
    var holder = document.createElement('div');
    holder.innerHTML = sprite;
    document.body.insertBefore(holder.firstChild, document.body.firstChild);
  };

  DR.icon = function (name, cls) {
    return '<svg class="ic' + (cls ? ' ' + cls : '') + '" aria-hidden="true" focusable="false">' +
      '<use href="#i-' + name + '"/></svg>';
  };
})();
