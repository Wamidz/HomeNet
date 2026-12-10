// report-dom.js: run after a bundle on top of stub-dom.js to print what the page built. It waits 10 seconds of timer
// time, so use --virtual-time to get the report as soon as the page goes idle.
setTimeout(function () {
    var stats = window.__stubDomStats;
    var root = document.getElementById('root');
    var html = root ? root.innerHTML : '';
    console.log('[stub-dom] #root: ' + (root ? root.querySelectorAll('*').length : 0) + ' elements, ' + html.length + ' chars of HTML');
    console.log('[stub-dom] text: ' + JSON.stringify((root ? root.textContent : '').slice(0, 200)));
    console.log('[stub-dom] <style> rules: ' + stats.cssRules + ', nodes created: ' + stats.created + ', listeners: ' + stats.listeners);
    console.log('[stub-dom] requests: ' + (stats.fetches.length ? stats.fetches.join(', ') : 'none'));
    console.log('[stub-dom] location: ' + location.href);
    if (typeof __reportExtra === 'function') __reportExtra();
}, 10000);
