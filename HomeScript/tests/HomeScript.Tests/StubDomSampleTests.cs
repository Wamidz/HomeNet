using HomeScript.Runtime;

namespace HomeScript.Tests
{
    // samples/stub-dom.js is what the M3 bundle smoke run sits on, so it gets a few regression checks of its own.
    public class StubDomSampleTests : InterpreterTestBase
    {
        public StubDomSampleTests()
        {
            string dir = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(dir, "HomeScript.slnx"))) dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("repo root not found");
            Engine.Evaluate(File.ReadAllText(Path.Combine(dir, "samples", "stub-dom.js")), "stub-dom.js");
        }

        [Fact]
        public void Builds_a_document_with_root()
        {
            Assert.Equal("HTML,HEAD,BODY,root,true", Str("[document.documentElement.tagName, document.head.tagName, document.body.tagName, document.getElementById('root').id, window === this].join()"));
        }

        [Fact]
        public void Tree_edits_and_serialization()
        {
            Assert.Equal("<div id=\"a\" class=\"x y\"><span>hi</span>!</div>",
                Str("var d = document.createElement('div'); d.id = 'a'; d.className = 'x'; d.classList.add('y'); var s = document.createElement('span'); s.textContent = 'hi'; d.appendChild(document.createTextNode('!')); d.insertBefore(s, d.firstChild); d.outerHTML"));
        }

        [Fact]
        public void Attribute_selectors_with_spaces_in_values()
        {
            Assert.Equal("1,0", Str("var st = document.createElement('style'); st.setAttribute('data-emotion', 'css abc'); document.head.appendChild(st); [document.querySelectorAll('style[data-emotion^=\"css \"]').length, document.querySelectorAll('style[data-emotion^=\"mui \"]').length].join()"));
        }

        [Fact]
        public void Events_capture_and_bubble()
        {
            Assert.Equal("cap-root,target,bubble-root",
                Str("var r = document.getElementById('root'), b = document.createElement('button'); r.appendChild(b); var log = []; r.addEventListener('click', function () { log.push('cap-root') }, true); r.addEventListener('click', function () { log.push('bubble-root') }); b.addEventListener('click', function () { log.push('target') }); b.click(); log.join()"));
        }

        [Fact]
        public void Element_classes_and_style_sheets()
        {
            Assert.Equal("true,true,1", Str("var i = document.createElement('iframe'); var st = document.createElement('style'); document.head.appendChild(st); st.sheet.insertRule('.a{}', 0); [i instanceof HTMLIFrameElement, i instanceof HTMLElement, document.styleSheets.filter(function (s) { return s.ownerNode === st })[0].cssRules.length].join()"));
        }
    }
}
