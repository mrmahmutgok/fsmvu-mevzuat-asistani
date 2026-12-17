(function () {
  try {
    if (localStorage.getItem('fsmvu_dark_mode') === '1') {
      document.documentElement.classList.add('dark-mode-init');
      document.addEventListener('DOMContentLoaded', function () {
        document.body.classList.add('dark-mode');
      });
    }
  } catch (e) {}
})();
