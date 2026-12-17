/* Zero-FOUC Native Windows System Theme Sync & Standard Performance Pre-Initializer */
(function () {
  try {
    var mode = localStorage.getItem('fsmvu_theme_mode');
    if (mode !== 'system' && mode !== 'light' && mode !== 'dark') {
      mode = 'system';
    }
    var sysDark = !!(window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches);
    var isDark = mode === 'dark' ? true : (mode === 'light' ? false : sysDark);
    document.documentElement.setAttribute('data-theme', isDark ? 'dark' : 'light');
    if (isDark) {
      document.documentElement.classList.add('dark-mode-init');
      document.documentElement.style.backgroundColor = '#0A1318';
    } else {
      document.documentElement.classList.remove('dark-mode-init');
      document.documentElement.style.backgroundColor = '#F4F7FA';
    }

    var collapsed = localStorage.getItem('fsmvu_sidebar_collapsed');
    if (collapsed === '1') {
      document.documentElement.classList.add('rail-collapsed-init');
    }

    // Clear any previously stuck automatic "lite" mode unless user explicitly chose lite in Settings
    var perfExplicit = localStorage.getItem('fsmvu_perf_explicit') === '1';
    var pref = perfExplicit ? (localStorage.getItem('fsmvu_perf_mode') || 'standard') : 'standard';
    document.documentElement.setAttribute('data-perf', pref === 'lite' ? 'lite' : 'standard');
  } catch (e) {
    document.documentElement.setAttribute('data-perf', 'standard');
  }
})();
