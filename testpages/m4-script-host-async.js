// async: runs as soon as it has loaded (after the scripts above it in the page), so it may come before or after
// the external script; it always runs before load.
console.log('3. async script (after line 1, anywhere before line 6)');
window.order.push('async');
