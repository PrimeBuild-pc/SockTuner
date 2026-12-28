(() => {
  const $ = s => document.querySelector(s), $$ = s => [...document.querySelectorAll(s)];
  const still = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const clamp = v => Math.min(1, Math.max(0, v));
  document.documentElement.classList.add('js');

  // hero: latency traces that spike around the pointer
  const canvas = $('#signal'), ctx = canvas.getContext('2d');
  let w, h, px = -999, visible = true;
  const size = () => {
    const d = Math.min(devicePixelRatio, 2);
    w = canvas.clientWidth; h = canvas.clientHeight;
    canvas.width = w * d; canvas.height = h * d;
    ctx.setTransform(d, 0, 0, d, 0, 0);
  };
  const draw = t => {
    ctx.clearRect(0, 0, w, h);
    for (let l = 0; l < 5; l++) {
      ctx.beginPath();
      for (let x = 0; x <= w; x += 6) {
        const near = Math.exp(-(((x - px) / 110) ** 2));
        const burst = Math.max(0, Math.sin(x * .006 - t * .0012 + l * 1.7)) ** 24;
        const y = h * (.16 + l * .13) + Math.sin(x * .05 + t * .004 + l) * (2 + near * 14)
          - burst * 46 * Math.sin(x * .22);
        x ? ctx.lineTo(x, y) : ctx.moveTo(x, y);
      }
      ctx.strokeStyle = `rgba(76,194,255,${.26 - l * .035})`;
      ctx.lineWidth = 1.5;
      ctx.stroke();
    }
  };
  const loop = t => { if (visible) draw(t); requestAnimationFrame(loop); };
  addEventListener('resize', () => { size(); if (still) draw(0); });
  addEventListener('pointermove', e => px = e.clientX, { passive: true });
  new IntersectionObserver(([e]) => visible = e.isIntersecting).observe(canvas);
  size();
  still ? draw(0) : requestAnimationFrame(loop);

  // scroll-linked: hero tilt, packet along the path, words lighting up
  const path = $('.path'), scenes = $$('.scene'), nodes = $$('#nodes li');
  const honest = $('#honest');
  honest.innerHTML = honest.textContent.trim().split(' ').map(word => `<span>${word}</span>`).join(' ');
  const words = [...honest.children];
  let queued = false;
  const onScroll = () => {
    queued = false;
    const vh = innerHeight;
    $('#heroShot').style.setProperty('--tilt', `${18 * (1 - clamp(scrollY / (vh * .7)))}deg`);

    const r = path.getBoundingClientRect();
    const p = clamp(-r.top / (r.height - vh));
    const last = scenes.length - 1;
    const at = Math.round(p * last);
    scenes.forEach((s, i) => s.classList.toggle('on', i === at));
    nodes.forEach((n, i) => n.classList.toggle('on', i <= at));
    $('#fill').style.transform = `scaleX(${p})`;
    $('#packet').style.left = `${p * 100}%`;
    $('.path-pin').style.setProperty('--x', `${8 + p * 84}%`);

    const b = honest.getBoundingClientRect();
    const lit = still ? words.length : clamp((vh * .85 - b.top) / (b.height + vh * .25)) * words.length;
    words.forEach((el, i) => el.classList.toggle('lit', i < lit));
  };
  addEventListener('scroll', () => { if (!queued) { queued = true; requestAnimationFrame(onScroll); } }, { passive: true });
  addEventListener('resize', onScroll);
  onScroll();

  const seen = new IntersectionObserver(list => list.forEach(e => {
    if (e.isIntersecting) { e.target.classList.add('in'); seen.unobserve(e.target); }
  }), { rootMargin: '0px 0px -8% 0px' });
  $$('.rise').forEach(el => seen.observe(el));

  // tour tabs
  const tabs = $$('[role=tab]'), shot = $('#shot');
  const pick = tab => {
    tabs.forEach(t => { t.setAttribute('aria-selected', t === tab); t.tabIndex = t === tab ? 0 : -1; });
    shot.classList.add('swap');
    const next = new Image();
    next.src = `img/${tab.dataset.img}.webp`;
    next.decode().catch(() => {}).then(() => {
      if (tab.getAttribute('aria-selected') !== 'true') return;
      shot.src = next.src;
      shot.alt = `${tab.textContent} screen`;
      $('#cap').textContent = tab.dataset.cap;
      shot.classList.remove('swap');
    });
  };
  tabs.forEach((tab, i) => {
    tab.tabIndex = i ? -1 : 0;
    tab.onclick = () => pick(tab);
    tab.onkeydown = e => {
      const step = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
      if (!step) return;
      const next = tabs[(i + step + tabs.length) % tabs.length];
      next.focus(); pick(next);
    };
  });

  // write-path simulation
  const value = $('#value'), log = $('#log'), preview = $('#preview'), apply = $('#apply'), undo = $('#undo');
  let timers = [];
  const say = (lines, done) => {
    timers.forEach(clearTimeout);
    log.innerHTML = '';
    preview.disabled = apply.disabled = undo.disabled = true;
    timers = lines.map(([text, cls], i) => setTimeout(() => {
      const li = document.createElement('li');
      li.textContent = text; li.className = cls || '';
      log.append(li);
      if (i === lines.length - 1) done();
    }, still ? 0 : i * 450));
  };
  preview.onclick = () => say([
    ['Dry run on a read-only store'],
    ['Current: Enabled. Proposed: Disabled'],
    ['Rollback would restore: Enabled'],
    ['Needs an adapter restart. Nothing written.', 'ok']
  ], () => { preview.disabled = apply.disabled = false; });
  apply.onclick = () => {
    const drifted = $('#drift').checked;
    say(drifted ? [
      ['Elevated worker re-reads the driver'],
      ['Value changed since the preview'],
      ['Refused. Nothing written.', 'bad']
    ] : [
      ['Elevated worker re-reads the driver'],
      ['Still advertised, unchanged since preview'],
      ['Written, then read back: Disabled'],
      ['Audit entry recorded'],
      ['Adapter restarted, link is back', 'ok']
    ], () => {
      preview.disabled = false;
      if (!drifted) { value.textContent = 'Disabled'; value.classList.add('changed'); undo.disabled = false; preview.disabled = true; }
    });
  };
  undo.onclick = () => say([
    ['Restoring the captured value'],
    ['Read back: Enabled', 'ok']
  ], () => { value.textContent = 'Enabled'; value.classList.remove('changed'); preview.disabled = false; });

  // language cycler
  const hello = [['en','English'],['it','Italiano'],['fr','Français'],['de','Deutsch'],['es','Español'],['pt','Português (Brasil)'],['ja','日本語'],['ko','한국어'],['zh-Hans','简体中文'],['zh-Hant','繁體中文'],['ru','Русский'],['uk','Українська'],['pl','Polski'],['tr','Türkçe'],['hu','Magyar'],['vi','Tiếng Việt'],['id','Bahasa Indonesia'],['he','עברית'],['ar','العربية'],['fa','فارسی']];
  let n = 0;
  if (still) $('#lang').textContent = hello.map(x => x[1]).join(', ');
  else setInterval(() => {
    const [code, name] = hello[++n % hello.length];
    $('#lang').lang = code; $('#lang').textContent = name;
  }, 1100);

  $('#copy').onclick = e => navigator.clipboard.writeText('Get-FileHash .\\SockTuner-*-win-x64.zip')
    .then(() => e.target.textContent = 'Copied', () => e.target.textContent = 'Select and copy');

  // newest release (betas included), so the buttons never go stale; the Releases page is the fallback
  fetch('https://api.github.com/repos/PrimeBuild-pc/SockTuner/releases?per_page=10')
    .then(r => r.ok ? r.json() : [])
    .then(list => {
      // the API orders by tag commit date, so pick the latest publication ourselves
      const rel = list.sort((a, b) => b.published_at?.localeCompare(a.published_at))[0];
      const zip = rel?.assets.find(a => a.name.endsWith('win-x64.zip'));
      if (!zip || !zip.browser_download_url.startsWith('https://github.com/PrimeBuild-pc/SockTuner/')) return;
      $$('.dl').forEach(a => a.href = zip.browser_download_url);
      $('#version').textContent = `Latest: ${rel.tag_name}.`;
    })
    .catch(() => {});
})();
