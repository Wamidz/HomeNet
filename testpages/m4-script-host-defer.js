// defer: runs after all parser-blocking scripts, before DOMContentLoaded.
console.log('4. defer script, readyState =', document.readyState);
window.order.push('defer');
