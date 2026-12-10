// External parser-blocking script: runs after the first inline script, before everything below it.
console.log('2. external script, page URL is', location.href);
window.order.push('external');
