/* Zero-FOUC Theme, Sidebar & Balanced Performance Pre-Initializer */
(function () {
  try {
    var dark = localStorage.getItem('fsmvu_dark_mode');
    if (dark === '1') {
      document.documentElement.classList.add('dark-mode-init');
    }

    var collapsed = localStorage.getItem('fsmvu_sidebar_collapsed');
    if (collapsed === '1') {
      document.documentElement.classList.add('rail-collapsed-init');
    }

    // Default to crisp standard glass/depth mode; only auto-enable lite on genuine low-end (<=2 cores) or reduced-motion
    var pref = localStorage.getItem('fsmvu_perf_mode') || 'standard';
    var isLite = false;
    if (pref === 'lite') {
      isLite = true;
    } else if (pref === 'auto') {
      var reducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      var veryLowCores = typeof navigator.hardwareConcurrency === 'number' && navigator.hardwareConcurrency > 0 && navigator.hardwareConcurrency <= 2;
      if (reducedMotion || veryLowCores) isLite = true;
    }
    document.documentElement.setAttribute('data-perf', isLite ? 'lite' : 'standard');
  } catch (e) {
    document.documentElement.setAttribute('data-perf', 'standard');
  }
})();
