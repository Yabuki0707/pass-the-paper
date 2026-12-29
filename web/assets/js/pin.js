/* ==========================================================================
   拿我纸来 NWZL — 访问口令验证页脚本
   严格遵循 CSP (script-src 'self')，无内联脚本，无 innerHTML 拼接。
   ========================================================================== */
(function () {
  'use strict';

  var form = document.getElementById('pin-form');
  var card = document.getElementById('pin-card');
  var input = document.getElementById('pin-input');
  var btn = document.getElementById('pin-submit');
  var msg = document.getElementById('pin-msg');

  if (!form || !input || !btn || !msg) return;

  function setError(text) {
    msg.textContent = text;
    if (card) {
      card.classList.remove('is-shake');
      void card.offsetWidth;
      card.classList.add('is-shake');
    }
  }

  function clearError() {
    msg.textContent = '';
  }

  input.addEventListener('input', clearError);

  form.addEventListener('submit', function (e) {
    e.preventDefault();
    var pin = input.value.trim();
    if (!pin) {
      setError('请输入访问口令');
      input.focus();
      return;
    }

    btn.disabled = true;
    btn.textContent = '验证中…';
    clearError();

    fetch('/api/auth/pin', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ pin: pin })
    })
      .then(function (resp) {
        if (resp.ok) {
          location.replace('/');
          return;
        }
        if (resp.status === 429) {
          var retry = resp.headers.get('Retry-After');
          setError(retry ? '尝试次数过多，请 ' + retry + ' 秒后再试' : '尝试次数过多，请稍后再试');
        } else if (resp.status === 401) {
          setError('口令不正确，请重试');
          input.select();
        } else {
          setError('验证失败（HTTP ' + resp.status + '）');
        }
        btn.disabled = false;
        btn.textContent = '解锁';
        input.focus();
      })
      .catch(function () {
        setError('网络错误，请检查服务是否运行');
        btn.disabled = false;
        btn.textContent = '解锁';
        input.focus();
      });
  });

  try { input.focus(); } catch (e) { /* 忽略 */ }
})();
