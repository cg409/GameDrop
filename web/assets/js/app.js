/* ==========================================================================
   GameDrop marketing site — interactions
   No dependencies. Everything degrades gracefully without JavaScript.
   ========================================================================== */
(function () {
  'use strict';

  var doc = document;
  var root = doc.documentElement;
  var reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)');

  function $(sel, ctx) { return (ctx || doc).querySelector(sel); }
  function $$(sel, ctx) { return Array.prototype.slice.call((ctx || doc).querySelectorAll(sel)); }
  function clamp(v, lo, hi) { return Math.min(hi, Math.max(lo, v)); }
  function pad2(n) { return (n < 10 ? '0' : '') + n; }
  function prefersReduced() { return reduceMotion.matches; }

  /* ---------- Toast ---------- */
  var toastTimer = 0;
  function showToast(message) {
    var toast = $('#toast');
    if (!toast) return;
    toast.textContent = message;
    toast.classList.add('is-visible');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { toast.classList.remove('is-visible'); }, 2800);
  }

  /* ---------- Header, scroll progress, back-to-top, scrollspy ---------- */
  function initScrollUI() {
    var header = $('#siteHeader');
    var progress = $('#scrollProgress');
    var toTop = $('#toTop');
    var navLinks = $$('.primary-nav a[data-nav]');
    var sections = ['how', 'features', 'inside', 'download', 'faq']
      .map(function (id) { return doc.getElementById(id); })
      .filter(Boolean);
    var ticking = false;

    function update() {
      ticking = false;
      var y = window.pageYOffset || root.scrollTop || 0;
      var max = Math.max(1, root.scrollHeight - window.innerHeight);
      if (header) header.classList.toggle('is-scrolled', y > 12);
      if (progress) progress.style.transform = 'scaleX(' + clamp(y / max, 0, 1).toFixed(4) + ')';
      if (toTop) toTop.classList.toggle('is-visible', y > 620);

      var probe = y + Math.max(140, Math.min(300, window.innerHeight * 0.3));
      var current = '';
      sections.forEach(function (section) {
        var top = section.getBoundingClientRect().top + y;
        if (top <= probe) current = section.id;
      });
      navLinks.forEach(function (link) {
        link.classList.toggle('is-current', link.getAttribute('href') === '#' + current);
      });
    }

    function onScroll() {
      if (!ticking) {
        ticking = true;
        window.requestAnimationFrame(update);
      }
    }

    window.addEventListener('scroll', onScroll, { passive: true });
    window.addEventListener('resize', onScroll);
    if (toTop) {
      toTop.addEventListener('click', function () {
        window.scrollTo({ top: 0, behavior: prefersReduced() ? 'auto' : 'smooth' });
      });
    }
    update();
  }

  /* ---------- Mobile navigation drawer ---------- */
  function initMenu() {
    var toggle = $('#menuToggle');
    var nav = $('#primaryNav');
    var header = $('#siteHeader');
    if (!toggle || !nav || !header) return;

    function setOpen(open) {
      doc.body.classList.toggle('menu-open', open);
      nav.classList.toggle('is-open', open);
      toggle.setAttribute('aria-expanded', String(open));
      toggle.setAttribute('aria-label', open ? 'Close menu' : 'Open menu');
    }

    toggle.addEventListener('click', function () {
      setOpen(toggle.getAttribute('aria-expanded') !== 'true');
    });
    nav.addEventListener('click', function (event) {
      if (event.target.closest('a')) setOpen(false);
    });
    doc.addEventListener('keydown', function (event) {
      if (event.key === 'Escape' && toggle.getAttribute('aria-expanded') === 'true') {
        setOpen(false);
        toggle.focus();
      }
    });
    doc.addEventListener('click', function (event) {
      if (toggle.getAttribute('aria-expanded') === 'true' && !header.contains(event.target)) setOpen(false);
    });
    window.addEventListener('resize', function () {
      if (window.innerWidth > 860) setOpen(false);
    });
  }

  /* ---------- Scroll reveal ---------- */
  function initReveal() {
    var items = $$('[data-reveal]');
    if (!items.length) return;
    if (!('IntersectionObserver' in window) || prefersReduced()) {
      items.forEach(function (el) { el.classList.add('is-visible'); });
      return;
    }
    var io = new IntersectionObserver(function (entries, observer) {
      entries.forEach(function (entry) {
        if (entry.isIntersecting) {
          entry.target.classList.add('is-visible');
          observer.unobserve(entry.target);
        }
      });
    }, { rootMargin: '0px 0px -6% 0px', threshold: 0.05 });
    items.forEach(function (el) { io.observe(el); });
  }

  /* ---------- Animated stats ---------- */
  function initCounters() {
    var nodes = $$('[data-count]');
    if (!nodes.length || prefersReduced() || !('IntersectionObserver' in window)) return;

    function run(el) {
      var target = parseInt(el.getAttribute('data-count'), 10) || 0;
      if (target === 0) { el.textContent = '0'; return; }
      var start = 0;
      var duration = 900;
      var t0 = 0;
      el.textContent = '0';
      function step(now) {
        if (!t0) t0 = now;
        var p = clamp((now - t0) / duration, 0, 1);
        var eased = 1 - Math.pow(1 - p, 3);
        el.textContent = String(Math.round(start + (target - start) * eased));
        if (p < 1) window.requestAnimationFrame(step);
        else el.textContent = String(target);
      }
      window.requestAnimationFrame(step);
    }

    var io = new IntersectionObserver(function (entries, observer) {
      entries.forEach(function (entry) {
        if (entry.isIntersecting) {
          run(entry.target);
          observer.unobserve(entry.target);
        }
      });
    }, { threshold: 0.5 });
    nodes.forEach(function (el) { io.observe(el); });
  }

  /* ---------- Seamless capability ticker ---------- */
  function initTicker() {
    var track = $('#tickerTrack');
    if (!track) return;
    var group = $('.ticker-group', track);
    if (!group) return;
    var clone = group.cloneNode(true);
    clone.setAttribute('aria-hidden', 'true');
    track.appendChild(clone);
  }

  /* ---------- Hero ember canvas ---------- */
  function initEmbers() {
    var canvas = $('#emberCanvas');
    var hero = $('.hero');
    if (!canvas || !hero || !canvas.getContext) return;
    var ctx = canvas.getContext('2d');
    if (!ctx) return;

    var w = 0;
    var h = 0;
    var particles = [];
    var raf = 0;
    var inView = true;
    var colors = ['237,76,76', '255,122,102', '255,176,134', '244,239,232'];

    function spawn(initial) {
      var depth = Math.random();
      return {
        x: Math.random() * w,
        y: initial ? Math.random() * h : h + 12 + Math.random() * 40,
        r: 0.6 + Math.random() * 1.8,
        vx: (Math.random() - 0.5) * 0.24,
        vy: -(0.1 + depth * 0.42),
        alpha: 0.14 + Math.random() * 0.46,
        phase: Math.random() * Math.PI * 2,
        speed: 0.007 + Math.random() * 0.02,
        color: colors[Math.floor(Math.random() * colors.length)]
      };
    }

    function resize() {
      var rect = hero.getBoundingClientRect();
      w = Math.max(1, rect.width);
      h = Math.max(1, rect.height);
      var dpr = Math.min(2, window.devicePixelRatio || 1);
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      var count = clamp(Math.round((w * h) / 17000), 26, 78);
      particles = [];
      for (var i = 0; i < count; i++) particles.push(spawn(true));
      if (prefersReduced()) drawStatic();
    }

    function drawStatic() {
      ctx.clearRect(0, 0, w, h);
      particles.forEach(function (p) {
        ctx.fillStyle = 'rgba(' + p.color + ',' + (p.alpha * 0.55).toFixed(3) + ')';
        ctx.beginPath();
        ctx.arc(p.x, p.y, p.r * 1.5, 0, Math.PI * 2);
        ctx.fill();
      });
    }

    function frame() {
      raf = 0;
      if (prefersReduced() || !inView || doc.hidden) return;
      ctx.clearRect(0, 0, w, h);
      ctx.globalCompositeOperation = 'lighter';
      for (var i = 0; i < particles.length; i++) {
        var p = particles[i];
        p.x += p.vx;
        p.y += p.vy;
        p.phase += p.speed;
        if (p.y < -24 || p.x < -28 || p.x > w + 28) {
          var fresh = spawn(false);
          p.x = fresh.x; p.y = fresh.y; p.r = fresh.r; p.vx = fresh.vx; p.vy = fresh.vy;
          p.alpha = fresh.alpha; p.phase = fresh.phase; p.speed = fresh.speed; p.color = fresh.color;
        }
        var a = p.alpha * (0.58 + 0.42 * Math.sin(p.phase));
        var glow = p.r * 3.4;
        var g = ctx.createRadialGradient(p.x, p.y, 0, p.x, p.y, glow);
        g.addColorStop(0, 'rgba(' + p.color + ',' + a.toFixed(3) + ')');
        g.addColorStop(0.35, 'rgba(' + p.color + ',' + (a * 0.42).toFixed(3) + ')');
        g.addColorStop(1, 'rgba(' + p.color + ',0)');
        ctx.fillStyle = g;
        ctx.beginPath();
        ctx.arc(p.x, p.y, glow, 0, Math.PI * 2);
        ctx.fill();
        ctx.fillStyle = 'rgba(255,236,226,' + (a * 0.78).toFixed(3) + ')';
        ctx.beginPath();
        ctx.arc(p.x, p.y, p.r * 0.55, 0, Math.PI * 2);
        ctx.fill();
      }
      ctx.globalCompositeOperation = 'source-over';
      raf = window.requestAnimationFrame(frame);
    }

    function start() {
      if (raf || prefersReduced()) return;
      raf = window.requestAnimationFrame(frame);
    }

    resize();

    var resizeTimer = 0;
    window.addEventListener('resize', function () {
      clearTimeout(resizeTimer);
      resizeTimer = setTimeout(resize, 180);
    });

    if ('IntersectionObserver' in window) {
      var io = new IntersectionObserver(function (entries) {
        entries.forEach(function (entry) { inView = entry.isIntersecting; });
        if (inView) start(); else if (raf) { window.cancelAnimationFrame(raf); raf = 0; }
      }, { threshold: 0.01 });
      io.observe(hero);
    }

    doc.addEventListener('visibilitychange', function () {
      if (doc.hidden) {
        if (raf) { window.cancelAnimationFrame(raf); raf = 0; }
      } else if (inView) {
        start();
      }
    });

    reduceMotion.addEventListener('change', function () {
      if (prefersReduced()) {
        if (raf) { window.cancelAnimationFrame(raf); raf = 0; }
        drawStatic();
      } else {
        start();
      }
    });
  }

  /* ---------- Hero pointer tilt + glow parallax ---------- */
  function initHeroMotion() {
    var hero = $('.hero');
    var visual = $('#heroVisual');
    var stage = $('#hvStage');
    var backdrop = $('.hero-backdrop');
    if (!hero || !visual || !stage) return;
    if (prefersReduced() || !window.matchMedia('(hover: hover) and (pointer: fine)').matches) return;

    var tx = 2, ty = -7;
    var cx = 2, cy = -7;
    var raf = 0;

    function render() {
      raf = 0;
      cx += (tx - cx) * 0.14;
      cy += (ty - cy) * 0.14;
      stage.style.setProperty('--tilt-x', cx.toFixed(3) + 'deg');
      stage.style.setProperty('--tilt-y', cy.toFixed(3) + 'deg');
      if (Math.abs(tx - cx) > 0.015 || Math.abs(ty - cy) > 0.015) {
        raf = window.requestAnimationFrame(render);
      } else {
        stage.classList.remove('is-tilting');
      }
    }
    function kick() {
      if (!raf) raf = window.requestAnimationFrame(render);
    }

    visual.addEventListener('pointerenter', function () {
      stage.classList.add('is-tilting');
      kick();
    });
    visual.addEventListener('pointermove', function (event) {
      var r = visual.getBoundingClientRect();
      var px = clamp((event.clientX - r.left) / r.width, 0, 1);
      var py = clamp((event.clientY - r.top) / r.height, 0, 1);
      ty = -7 + (px - 0.5) * 12;
      tx = 2 - (py - 0.5) * 9;
      kick();
    });
    visual.addEventListener('pointerleave', function () {
      tx = 2; ty = -7;
      kick();
    });

    if (backdrop) {
      hero.addEventListener('pointermove', function (event) {
        var r = hero.getBoundingClientRect();
        var px = (event.clientX - r.left) / r.width - 0.5;
        var py = (event.clientY - r.top) / r.height - 0.5;
        backdrop.style.setProperty('--gx', (px * 44).toFixed(1) + 'px');
        backdrop.style.setProperty('--gy', (py * 32).toFixed(1) + 'px');
      }, { passive: true });
      hero.addEventListener('pointerleave', function () {
        backdrop.style.setProperty('--gx', '0px');
        backdrop.style.setProperty('--gy', '0px');
      });
    }
  }

  /* ---------- Workflow stepper (auto-advance + manual control) ---------- */
  function initWorkflow() {
    var flow = $('#workflow');
    if (!flow) return;
    var tabs = $$('.step', flow);
    var panels = $$('.step-panel', flow);
    var stageLabel = $('#stageLabel');
    if (!tabs.length || tabs.length !== panels.length) return;

    var labels = [
      'Step 01 — Link intake',
      'Step 02 — Review & choose',
      'Step 03 — Download',
      'Step 04 — Install & play'
    ];
    var PERIOD = 9000;
    var index = 0;
    var timer = 0;
    var remaining = PERIOD;
    var startedAt = 0;
    var paused = false;
    var inView = true;

    function clearTimer() {
      if (timer) { clearTimeout(timer); timer = 0; }
    }
    function schedule(ms) {
      clearTimer();
      if (prefersReduced() || paused) return;
      startedAt = performance.now();
      timer = setTimeout(function () {
        timer = 0;
        if (!paused) select(index + 1, false);
      }, ms);
    }
    function pauseTimer() {
      if (paused || prefersReduced()) return;
      paused = true;
      flow.classList.add('is-paused');
      if (timer) {
        remaining = Math.max(200, remaining - (performance.now() - startedAt));
        clearTimer();
      }
    }
    function resumeTimer() {
      if (!paused) return;
      paused = false;
      flow.classList.remove('is-paused');
      if (!prefersReduced()) schedule(remaining);
    }
    function select(next, focusTab) {
      index = ((next % tabs.length) + tabs.length) % tabs.length;
      remaining = PERIOD;
      tabs.forEach(function (tab, i) {
        var on = i === index;
        tab.classList.toggle('is-active', on);
        tab.setAttribute('aria-selected', String(on));
        tab.tabIndex = on ? 0 : -1;
        if (on && focusTab) tab.focus();
      });
      panels.forEach(function (panel, i) {
        var on = i === index;
        panel.classList.toggle('is-active', on);
        if (on) panel.removeAttribute('hidden');
        else panel.setAttribute('hidden', '');
      });
      if (stageLabel) stageLabel.textContent = labels[index] || '';
      schedule(PERIOD);
    }

    tabs.forEach(function (tab, i) {
      tab.addEventListener('click', function (event) {
        select(i, false);
        if (event.detail > 0) tab.blur();
      });
      tab.addEventListener('keydown', function (event) {
        var n = null;
        if (event.key === 'ArrowDown' || event.key === 'ArrowRight') n = index + 1;
        else if (event.key === 'ArrowUp' || event.key === 'ArrowLeft') n = index - 1;
        else if (event.key === 'Home') n = 0;
        else if (event.key === 'End') n = tabs.length - 1;
        if (n !== null) {
          event.preventDefault();
          select(n, true);
        }
      });
    });

    flow.addEventListener('pointerenter', pauseTimer);
    flow.addEventListener('pointerleave', function () {
      if (!flow.contains(doc.activeElement)) resumeTimer();
    });
    flow.addEventListener('focusin', pauseTimer);
    flow.addEventListener('focusout', function (event) {
      if (!flow.contains(event.relatedTarget) && !flow.matches(':hover')) resumeTimer();
    });
    doc.addEventListener('visibilitychange', function () {
      if (doc.hidden) pauseTimer();
      else if (inView && !flow.matches(':hover') && !flow.contains(doc.activeElement)) resumeTimer();
    });

    if ('IntersectionObserver' in window) {
      var io = new IntersectionObserver(function (entries) {
        entries.forEach(function (entry) {
          inView = entry.isIntersecting;
          if (!inView) pauseTimer();
          else if (!flow.matches(':hover') && !flow.contains(doc.activeElement)) resumeTimer();
        });
      }, { threshold: 0.15 });
      io.observe(flow);
    }

    select(0, false);
  }

  /* ---------- Typing link inside step 1 mock ---------- */
  function initTypedLink() {
    var el = $('#typedLink');
    if (!el) return;
    var strings = ['magnet:?xt=urn:btih:9f2c4e7a1b8d', 'https://files.example/game-setup-1.4.bin'];
    if (prefersReduced()) {
      el.textContent = strings[0];
      return;
    }
    var s = 0;
    var i = 22;
    var deleting = false;
    function tick() {
      var panel = el.closest('.step-panel');
      if (!panel || !panel.classList.contains('is-active')) {
        setTimeout(tick, 450);
        return;
      }
      var full = strings[s];
      if (!deleting) {
        i += 1;
        el.textContent = full.slice(0, i);
        if (i >= full.length) {
          deleting = true;
          setTimeout(tick, 2300);
          return;
        }
        setTimeout(tick, 58);
      } else {
        i -= 2;
        if (i <= 0) {
          i = 0;
          deleting = false;
          s = (s + 1) % strings.length;
        }
        el.textContent = full.slice(0, Math.max(0, i));
        setTimeout(tick, deleting ? 26 : 360);
      }
    }
    el.textContent = strings[0].slice(0, i);
    setTimeout(tick, 1000);
  }

  /* ---------- Magnet switch demo ---------- */
  function initMagnetDemo() {
    var sw = $('#magnetSwitch');
    var chip = $('#magnetChip');
    var status = $('#magnetStatus');
    if (!sw) return;

    function render(on) {
      sw.classList.toggle('is-on', on);
      sw.setAttribute('aria-checked', String(on));
      if (chip) {
        chip.classList.toggle('is-on', on);
        chip.innerHTML = '<span class="dot"></span>' + (on ? 'Default handler' : 'Off');
      }
      if (status) {
        status.textContent = on
          ? 'On — magnet links open in GameDrop for review.'
          : 'Off — GameDrop’s own handler keys are removed.';
        status.classList.toggle('is-off', !on);
      }
    }

    sw.addEventListener('click', function () {
      render(!sw.classList.contains('is-on'));
    });
    render(true);
  }

  /* ---------- Runtime dependency check demo ---------- */
  function initDepsDemo() {
    var demo = $('#depsDemo');
    if (!demo) return;
    var btn = $('#depsReplay');
    var result = $('#depsResult');
    var rows = $$('.dep-row', demo);
    var statusEls = rows.map(function (row) { return $('.dep-status', row); });
    var timers = [];
    var running = false;

    function clearTimers() {
      timers.forEach(clearTimeout);
      timers = [];
    }
    function setRow(i, state, text) {
      if (!rows[i]) return;
      rows[i].setAttribute('data-state', state);
      if (statusEls[i]) statusEls[i].textContent = text;
    }
    function setResult(text, cls) {
      if (!result) return;
      result.textContent = text;
      result.classList.remove('is-done', 'is-install');
      if (cls) result.classList.add(cls);
    }
    function reset() {
      clearTimers();
      running = true;
      if (btn) btn.disabled = true;
      rows.forEach(function (row, i) { setRow(i, 'checking', 'Checking'); });
      setResult('Checking this PC…', '');
    }
    function finish() {
      clearTimers();
      rows.forEach(function (row, i) { setRow(i, 'present', i === 1 ? 'Installed' : 'Present'); });
      setResult('2 runtimes already present · 1 missing runtime installed silently · the game installer runs next.', 'is-done');
      running = false;
      if (btn) btn.disabled = false;
    }
    function play() {
      reset();
      if (prefersReduced()) { finish(); return; }
      function at(ms, fn) { timers.push(setTimeout(fn, ms)); }
      at(900, function () {
        setRow(0, 'present', 'Present');
        setResult('DirectX already on this PC. Checking the rest…', '');
      });
      at(1550, function () {
        setRow(2, 'present', 'Present');
        setResult('.NET Framework already on this PC. Checking Visual C++…', '');
      });
      at(2200, function () {
        setRow(1, 'install', 'Installing');
        setResult('Visual C++ is missing — fetching from Microsoft, verifying its signature, installing silently…', 'is-install');
      });
      at(3900, finish);
    }

    if (btn) btn.addEventListener('click', function () { if (!running) play(); });
    reset();
    if ('IntersectionObserver' in window) {
      var started = false;
      var io = new IntersectionObserver(function (entries) {
        entries.forEach(function (entry) {
          if (entry.isIntersecting && !started) {
            started = true;
            play();
            io.disconnect();
          }
        });
      }, { threshold: 0.35 });
      io.observe(demo);
    } else {
      play();
    }
  }

  /* ---------- Schedule demo ---------- */
  function initScheduleDemo() {
    var start = $('#schedStart');
    var stop = $('#schedStop');
    if (!start || !stop) return;
    var startOut = $('#schedStartOut');
    var stopOut = $('#schedStopOut');
    var rule = $('#schedRule');
    var win = $('#schedWindow');
    var badge = $('#scheduleDemo .sched-badge');

    function fmt(mins) {
      return pad2(Math.floor(mins / 60)) + ':' + pad2(mins % 60);
    }
    function render() {
      var a = parseInt(start.value, 10) || 0;
      var b = parseInt(stop.value, 10) || 0;
      if (startOut) startOut.textContent = fmt(a);
      if (stopOut) stopOut.textContent = fmt(b);
      start.style.setProperty('--fill', ((a / 1410) * 100).toFixed(1) + '%');
      stop.style.setProperty('--fill', ((b / 1410) * 100).toFixed(1) + '%');
      start.setAttribute('aria-valuetext', fmt(a));
      stop.setAttribute('aria-valuetext', fmt(b));
      if (!win || !rule) return;

      var open = false;
      if (a === b) {
        rule.textContent = 'Open all day · start and stop are both ' + fmt(a);
        win.style.left = '0%';
        win.style.width = '100%';
        win.style.background = '';
        open = true;
      } else if (a < b) {
        rule.textContent = 'Allowed ' + fmt(a) + ' – ' + fmt(b) + ' · same day';
        win.style.left = ((a / 1440) * 100).toFixed(3) + '%';
        win.style.width = (((b - a) / 1440) * 100).toFixed(3) + '%';
        win.style.background = '';
      } else {
        rule.textContent = 'Allowed ' + fmt(a) + ' – ' + fmt(b) + ' · overnight, wraps midnight';
        var stopPct = ((b / 1440) * 100).toFixed(3);
        var startPct = ((a / 1440) * 100).toFixed(3);
        win.style.left = '0%';
        win.style.width = '100%';
        win.style.background =
          'linear-gradient(180deg, rgba(255,255,255,.12), rgba(0,0,0,.06)), ' +
          'linear-gradient(90deg, rgba(237,76,76,.58) 0 ' + stopPct + '%, rgba(237,76,76,0) ' + stopPct + '% ' + startPct + '%, rgba(237,76,76,.58) ' + startPct + '% 100%)';
      }
      if (badge) {
        badge.classList.toggle('is-open', open);
        badge.innerHTML = '<span class="dot"></span>' + (open ? 'Open 24 h' : 'Scheduled');
      }
    }

    start.addEventListener('input', render);
    stop.addEventListener('input', render);
    render();
  }

  /* ---------- Honest ETA demo ---------- */
  function initEtaDemo() {
    var demo = $('#etaDemo');
    if (!demo) return;
    var btn = $('#etaStall');
    var label = $('#etaLabel');
    var value = $('#etaValue');
    var reassure = $('#etaReassure');
    var readout = $('.eta-readout', demo);
    if (!btn || !label || !value || !reassure || !readout) return;

    var remaining = 760;
    var countdown = 0;
    var stalled = false;

    function fmt(sec) {
      return Math.floor(sec / 60) + ':' + pad2(sec % 60);
    }
    function paint() { value.textContent = fmt(remaining); }
    function tick() {
      remaining -= 1;
      if (remaining < 0) remaining = 760;
      if (!stalled) paint();
    }
    function startCountdown() {
      if (prefersReduced() || countdown || stalled) return;
      countdown = setInterval(tick, 1000);
      paint();
    }
    function stopCountdown() {
      if (countdown) { clearInterval(countdown); countdown = 0; }
    }
    function setButton(text) {
      btn.innerHTML = '<svg class="icon"><use href="#i-alert"/></svg>' + text;
    }

    reassure.setAttribute('aria-live', 'polite');

    btn.addEventListener('click', function () {
      if (stalled) return;
      stalled = true;
      stopCountdown();
      readout.classList.add('is-stall');
      label.textContent = 'Status';
      value.textContent = 'Still working…';
      reassure.textContent = 'No bytes written for 30 seconds. The installer is still running — not frozen.';
      btn.disabled = true;
      setButton('Stall running…');
      setTimeout(function () {
        stalled = false;
        readout.classList.remove('is-stall');
        label.textContent = 'Remaining';
        paint();
        reassure.textContent = 'Back to normal — the countdown resumed where it left off.';
        btn.disabled = false;
        setButton('Simulate a 30-second stall');
        if (!prefersReduced()) startCountdown();
      }, prefersReduced() ? 1500 : 3800);
    });

    paint();
    if ('IntersectionObserver' in window && !prefersReduced()) {
      var io = new IntersectionObserver(function (entries) {
        entries.forEach(function (entry) {
          if (entry.isIntersecting) startCountdown();
          else if (!stalled) stopCountdown();
        });
      }, { threshold: 0.3 });
      io.observe(demo);
    } else if (!prefersReduced()) {
      startCountdown();
    }
  }

  /* ---------- Screenshot gallery tabs ---------- */
  function initGallery() {
    var gallery = $('#gallery');
    if (!gallery) return;
    var tabs = $$('.g-tab', gallery);
    var shots = $$('.g-shot', gallery);
    if (!tabs.length || tabs.length !== shots.length) return;

    function select(next, focusTab) {
      var index = ((next % tabs.length) + tabs.length) % tabs.length;
      tabs.forEach(function (tab, i) {
        var on = i === index;
        tab.classList.toggle('is-active', on);
        tab.setAttribute('aria-selected', String(on));
        tab.tabIndex = on ? 0 : -1;
        if (on && focusTab) tab.focus();
      });
      shots.forEach(function (shot, i) {
        var on = i === index;
        shot.classList.toggle('is-active', on);
        if (on) shot.removeAttribute('hidden');
        else shot.setAttribute('hidden', '');
      });
    }

    tabs.forEach(function (tab, i) {
      tab.addEventListener('click', function () { select(i, false); });
      tab.addEventListener('keydown', function (event) {
        var horizontal = window.matchMedia('(max-width: 960px)').matches;
        var n = null;
        if (event.key === 'ArrowRight') n = i + 1;
        else if (event.key === 'ArrowLeft') n = i - 1;
        else if (!horizontal && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) {
          n = event.key === 'ArrowDown' ? i + 1 : i - 1;
        } else if (event.key === 'Home') n = 0;
        else if (event.key === 'End') n = tabs.length - 1;
        if (n !== null) {
          event.preventDefault();
          select(n, true);
        }
      });
    });

    select(0, false);
  }

  /* ---------- FAQ accordion ---------- */
  function initFaq() {
    var items = $$('.faq-item');
    if (!items.length) return;

    function setOpen(item, open) {
      var btn = $('.faq-q', item);
      var answer = $('.faq-a', item);
      item.classList.toggle('is-open', open);
      if (btn) btn.setAttribute('aria-expanded', String(open));
      if (answer) {
        if (open) {
          answer.removeAttribute('aria-hidden');
          answer.inert = false;
        } else {
          answer.setAttribute('aria-hidden', 'true');
          answer.inert = true;
        }
      }
    }

    items.forEach(function (item) {
      var btn = $('.faq-q', item);
      if (!btn) return;
      setOpen(item, item.classList.contains('is-open'));
      btn.addEventListener('click', function () {
        var wasOpen = item.classList.contains('is-open');
        items.forEach(function (other) {
          setOpen(other, other === item ? !wasOpen : false);
        });
      });
    });
  }

  /* ---------- Copy SHA-256 ---------- */
  function copyToClipboard(text) {
    if (navigator.clipboard && window.isSecureContext) {
      return navigator.clipboard.writeText(text).then(
        function () { return true; },
        function () { return legacyCopy(text); }
      );
    }
    return Promise.resolve(legacyCopy(text));
  }
  function legacyCopy(text) {
    try {
      var area = doc.createElement('textarea');
      area.value = text;
      area.setAttribute('readonly', '');
      area.style.position = 'fixed';
      area.style.top = '-1000px';
      area.style.opacity = '0';
      doc.body.appendChild(area);
      area.select();
      area.setSelectionRange(0, text.length);
      var ok = doc.execCommand('copy');
      area.parentNode.removeChild(area);
      return ok;
    } catch (err) {
      return false;
    }
  }
  function initCopyHash() {
    var btn = $('#copyHash');
    if (!btn) return;
    var hash = btn.getAttribute('data-hash') || '';
    var label = $('span', btn);
    var iconUse = $('use', btn);
    var resetTimer = 0;

    btn.addEventListener('click', function () {
      copyToClipboard(hash).then(function (ok) {
        if (ok) {
          btn.classList.add('is-copied');
          if (label) label.textContent = 'Copied';
          if (iconUse) iconUse.setAttribute('href', '#i-check');
          showToast('SHA-256 copied to clipboard');
        } else {
          var value = $('#hashValue');
          if (value && window.getSelection) {
            var range = doc.createRange();
            range.selectNodeContents(value);
            var selection = window.getSelection();
            selection.removeAllRanges();
            selection.addRange(range);
          }
          showToast('Couldn’t copy automatically — the hash is selected, press Ctrl+C.');
        }
        clearTimeout(resetTimer);
        resetTimer = setTimeout(function () {
          btn.classList.remove('is-copied');
          if (label) label.textContent = 'Copy';
          if (iconUse) iconUse.setAttribute('href', '#i-copy');
        }, 2200);
      });
    });
  }

  /* ---------- Pointer spotlight on bento cards ---------- */
  function initCardSpotlight() {
    if (!window.matchMedia('(hover: hover) and (pointer: fine)').matches) return;
    $$('.card').forEach(function (card) {
      card.addEventListener('pointermove', function (event) {
        var rect = card.getBoundingClientRect();
        card.style.setProperty('--mx', (event.clientX - rect.left).toFixed(0) + 'px');
        card.style.setProperty('--my', (event.clientY - rect.top).toFixed(0) + 'px');
      }, { passive: true });
    });
  }

  /* ---------- Boot ---------- */
  function boot() {
    var features = [
      ['scroll', initScrollUI],
      ['menu', initMenu],
      ['reveal', initReveal],
      ['counters', initCounters],
      ['ticker', initTicker],
      ['embers', initEmbers],
      ['hero-motion', initHeroMotion],
      ['workflow', initWorkflow],
      ['typed-link', initTypedLink],
      ['magnet-demo', initMagnetDemo],
      ['deps-demo', initDepsDemo],
      ['schedule-demo', initScheduleDemo],
      ['eta-demo', initEtaDemo],
      ['gallery', initGallery],
      ['faq', initFaq],
      ['copy-hash', initCopyHash],
      ['spotlight', initCardSpotlight]
    ];
    features.forEach(function (pair) {
      try {
        pair[1]();
      } catch (err) {
        if (window.console && console.error) console.error('[GameDrop] ' + pair[0] + ' failed:', err);
      }
    });
  }

  if (doc.readyState === 'loading') doc.addEventListener('DOMContentLoaded', boot);
  else boot();
})();
