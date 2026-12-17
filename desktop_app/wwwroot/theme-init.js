(function () {
  try {
    var root = document.documentElement;
    if (localStorage.getItem('fsmvu_dark_mode') === '1') {
      root.classList.add('dark-mode-init');
      document.addEventListener('DOMContentLoaded', function () {
        document.body.classList.add('dark-mode');
        root.classList.remove('dark-mode-init');
      });
    }
    var savedPerf = localStorage.getItem('fsmvu_perf_mode') || 'auto';
    var reducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var lowHw = (navigator.hardwareConcurrency && navigator.hardwareConcurrency <= 4) ||
                (navigator.deviceMemory && navigator.deviceMemory <= 4);
    var effectivePerf = savedPerf === 'lite' ? 'lite' : (savedPerf === 'full' ? 'full' : ((reducedMotion || lowHw) ? 'lite' : 'full'));
    root.setAttribute('data-perf', effectivePerf);

    if (localStorage.getItem('fsmvu_sidebar_collapsed') === '1') {
      root.classList.add('rail-collapsed-init');
    }
  } catch (e) {}
})();
