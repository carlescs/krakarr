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
