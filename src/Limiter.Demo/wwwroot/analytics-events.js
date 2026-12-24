(() => {
  const seen = new Set();
  function report(kind, error) {
    const type = [TypeError, RangeError, ReferenceError, SyntaxError].find(
      ctor => error instanceof ctor
    )?.name || 'Error';
    const key = kind + '/' + type;
    if (seen.size >= 3 || seen.has(key)) return;
    seen.add(key);
    window.umami?.track('client_error', { kind, type });
  }
  window.addEventListener('error', event => report('exception', event.error));
  window.addEventListener('unhandledrejection', event => report('rejection', event.reason));
})();
