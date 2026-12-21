(function () {
  const root = document.documentElement;
  const savedTheme = localStorage.getItem('krakarr-docs-theme');
  if (savedTheme === 'light') {
    root.classList.add('light');
  }

  const themeBtn = document.getElementById('theme-toggle');
  const syncThemeLabel = () => {
    if (!themeBtn) return;
    const isLight = root.classList.contains('light');
    themeBtn.setAttribute('aria-label', isLight ? 'Switch to dark theme' : 'Switch to light theme');
    themeBtn.textContent = isLight ? 'Dark' : 'Light';
  };
  syncThemeLabel();

  if (themeBtn) {
    themeBtn.addEventListener('click', () => {
      root.classList.toggle('light');
      localStorage.setItem('krakarr-docs-theme', root.classList.contains('light') ? 'light' : 'dark');
      syncThemeLabel();
    });
  }

  // Tabs
  document.querySelectorAll('[data-tabs]').forEach((group) => {
    const buttons = group.querySelectorAll('[role="tab"]');
    const panels = group.querySelectorAll('[role="tabpanel"]');
    buttons.forEach((btn) => {
      btn.addEventListener('click', () => {
        const target = btn.getAttribute('aria-controls');
        buttons.forEach((b) => b.setAttribute('aria-selected', String(b === btn)));
        panels.forEach((p) => p.classList.toggle('active', p.id === target));
      });
    });
  });

  // Copy buttons
  document.querySelectorAll('[data-copy-target]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      const id = btn.getAttribute('data-copy-target');
      const el = id ? document.getElementById(id) : null;
      if (!el) return;
      const text = el.innerText.trim();
      try {
        await navigator.clipboard.writeText(text);
        const orig = btn.textContent;
        btn.textContent = 'Copied';
        setTimeout(() => {
          btn.textContent = orig;
        }, 1600);
      } catch {
        // Ignore clipboard errors in restricted contexts
      }
    });
  });
})();

  // Screenshot Carousel
  document.querySelectorAll('[data-carousel]').forEach((carousel) => {
    const track = carousel.querySelector('[data-carousel-track]');
    const slides = Array.from(carousel.querySelectorAll('.carousel-slide'));
    const dots = Array.from(carousel.querySelectorAll('[data-carousel-dot]'));
    const titleEl = carousel.querySelector('[data-carousel-title]');
    const counterEl = carousel.querySelector('[data-carousel-counter]');
    const captionEl = carousel.querySelector('[data-carousel-caption]');
    const prevBtn = carousel.querySelector('[data-carousel-prev]');
    const nextBtn = carousel.querySelector('[data-carousel-next]');
    if (!track || slides.length === 0) return;

    let index = 0;
    const goTo = (next) => {
      index = (next + slides.length) % slides.length;
      track.style.transform = `translateX(-${index * 100}%)`;
      const slide = slides[index];
      if (titleEl) titleEl.textContent = slide.dataset.title || '';
      if (captionEl) captionEl.textContent = slide.dataset.caption || '';
      if (counterEl) counterEl.textContent = `${index + 1} / ${slides.length}`;
      dots.forEach((d, i) => {
        d.classList.toggle('active', i === index);
        d.setAttribute('aria-selected', String(i === index));
      });
    };

    prevBtn?.addEventListener('click', () => goTo(index - 1));
    nextBtn?.addEventListener('click', () => goTo(index + 1));
    dots.forEach((dot, i) => dot.addEventListener('click', () => goTo(i)));
    carousel.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowLeft') goTo(index - 1);
      if (e.key === 'ArrowRight') goTo(index + 1);
    });

    let touchStartX = 0;
    track.addEventListener('touchstart', (e) => {
      touchStartX = e.changedTouches[0].clientX;
    }, { passive: true });
    track.addEventListener('touchend', (e) => {
      const dx = e.changedTouches[0].clientX - touchStartX;
      if (Math.abs(dx) > 40) goTo(dx < 0 ? index + 1 : index - 1);
    }, { passive: true });
  });
