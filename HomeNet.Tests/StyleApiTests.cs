namespace HomeNet.Tests
{
    // Milestone 6: getComputedStyle, the CSSOM and element sizes as page scripts see them.
    public class StyleApiTests
    {
        private const string Page = @"<!DOCTYPE html><html><head>
            <style>
                :root { --accent: rgb(0, 164, 220); }
                .card { color: var(--accent); padding: 10px; width: 200px; }
                #main .card { font-size: 2em; }
                .hidden { display: none !important; }
                p { margin: 0; }
                @media (max-width: 600px) { .card { width: 100px; } }
            </style></head>
            <body><div id=main><div class='card' id=c style='padding-left: 4px'>Card <span id=s>text</span></div>
            <p id=p hidden>hidden by attribute</p><div class=hidden id=h style='display:block'>x</div></div></body></html>";

        [Fact]
        public void GetComputedStyle_runs_the_cascade()
        {
            var page = new DomTestPage(Page);
            Assert.Equal("rgb(0, 164, 220)|32px|4px|10px|block|200px", page.Eval(@"
                var cs = getComputedStyle(document.getElementById('c'));
                [cs.color, cs.fontSize, cs.paddingLeft, cs.getPropertyValue('padding-right'), cs.display, cs.width].join('|')"));
            Assert.Equal("rgb(0, 164, 220)|32px|inline", page.Eval("var ss = getComputedStyle(document.getElementById('s')); ss.color + '|' + ss.fontSize + '|' + ss.display"));
            Assert.Equal("none|none|block|none", page.Eval(@"
                [getComputedStyle(document.getElementById('p')).display, getComputedStyle(document.getElementById('h')).display,
                 getComputedStyle(document.body).display, getComputedStyle(document.head).display].join('|')"));
            Assert.Equal("NoModificationAllowedError", page.Eval("try { getComputedStyle(document.body).color = 'red'; getComputedStyle(document.body).setProperty('color', 'red'); 'no' } catch (e) { e.name }"));
            Assert.Equal("700", page.Eval("var b = document.createElement('h2'); document.body.appendChild(b); getComputedStyle(b).fontWeight"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Media_rules_follow_the_viewport()
        {
            var page = new DomTestPage(Page);
            Assert.Equal("200px", page.Eval("getComputedStyle(document.getElementById('c')).width"));
            page.Resize(500, 800);
            Assert.Equal("100px", page.Eval("getComputedStyle(document.getElementById('c')).width"));
        }

        [Fact]
        public void InsertRule_changes_styles_and_reaches_the_rendered_page()
        {
            var page = new DomTestPage("<html><head><style id=st></style></head><body><div class=x id=d>x</div></body></html>");
            Assert.Equal("1|0|.x { color: red; }|1", page.Eval(@"
                var sheet = document.getElementById('st').sheet;
                if (sheet !== document.styleSheets[0]) throw new Error('not the same sheet');
                var count = document.styleSheets.length;
                var i = sheet.insertRule('.x { color: red; }', 0);
                count + '|' + i + '|' + sheet.cssRules[0].cssText + '|' + sheet.cssRules.length"));
            Assert.Equal("red|block", page.Eval("var d = document.getElementById('d'); getComputedStyle(d).color + '|' + getComputedStyle(d).display"));

            var update = page.Dom.TakeUpdate();
            Assert.True(update.StylesChanged);
            var renderedStyle = update.Document!.Descendants().First(n => n.IsElement && n.TagName == "style");
            Assert.Equal(".x { color: red; }", renderedStyle.EffectiveSheetText);

            Assert.Equal("green|.x { color: green; }", page.Eval(@"
                sheet.cssRules[0].style.color = 'green';
                getComputedStyle(d).color + '|' + sheet.cssRules[0].cssText"));
            Assert.Equal("2|@media (min-width: 10px)|1", page.Eval(@"
                sheet.insertRule('@media (min-width: 10px) { .x { display: flex; } }', 1);
                sheet.cssRules.length + '|' + '@media ' + sheet.cssRules[1].media.mediaText + '|' + sheet.cssRules[1].cssRules.length"));
            Assert.Equal("flex", page.Eval("getComputedStyle(d).display"));
            Assert.Equal("IndexSizeError SyntaxError", page.Eval(@"
                var e1 = '', e2 = '';
                try { sheet.insertRule('.y{}', 9); } catch (e) { e1 = e.name; }
                try { sheet.insertRule('not css', 0); } catch (e) { e2 = e.name; }
                e1 + ' ' + e2"));
            Assert.Equal("1|inline", page.Eval("sheet.deleteRule(0); sheet.deleteRule(0); document.getElementById('st').textContent = '.x { display: inline }'; sheet.cssRules.length + '|' + getComputedStyle(d).display"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Constructed_sheets_can_be_adopted()
        {
            var page = new DomTestPage("<body><b id=b>x</b></body>");
            Assert.Equal("italic|0", page.Eval(@"
                var sheet = new CSSStyleSheet();
                sheet.replaceSync('b { font-style: italic }');
                document.adoptedStyleSheets = [sheet];
                getComputedStyle(document.getElementById('b')).fontStyle + '|' + document.styleSheets.length"));
        }

        [Fact]
        public void Element_sizes_are_estimated_and_hidden_elements_have_none()
        {
            var page = new DomTestPage(@"<html><head><style>body { margin: 0 } .box { width: 300px; height: 50px; padding: 5px; } .wide { padding: 0 20px }</style></head>
                <body><div class=box id=a>A</div><div class=wide id=w><p id=p>Some text</p></div><div id=n style='display:none'><span id=inner>x</span></div></body></html>");
            Assert.Equal("310 60 0 0", page.Eval("var a = document.getElementById('a'); [a.offsetWidth, a.offsetHeight, a.offsetTop, a.offsetLeft].join(' ')"));
            Assert.Equal("1280 1240 60 20", page.Eval(@"
                var w = document.getElementById('w'), p = document.getElementById('p');
                var r = p.getBoundingClientRect();
                [w.offsetWidth, p.offsetWidth, r.top, r.left].join(' ')"));
            Assert.Equal("0 0 true 0", page.Eval(@"
                var inner = document.getElementById('inner');
                [inner.offsetWidth, inner.offsetHeight, inner.offsetParent === null, inner.getClientRects().length].join(' ')"));
            Assert.Equal("true 1280 800", page.Eval("[document.getElementById('a').offsetParent === document.body, document.documentElement.clientWidth, document.documentElement.clientHeight].join(' ')"));
            Assert.True(double.Parse(page.Eval("document.getElementById('p').offsetHeight")) > 0);
            page.AssertNoErrors();
        }

        [Fact]
        public void Inserted_stylesheet_links_load_apply_and_fire_load_or_error()
        {
            // webpack's mini-css-extract runtime: Jellyfin's plugins wait for this load event before the app renders
            var page = new DomTestPage();
            page.StyleFiles["https://example.test/app/plugin.css"] = ".plugin { color: rgb(1, 2, 3); }";
            page.Run(@"
                var log = [];
                var el = document.createElement('div'); el.className = 'plugin'; document.body.appendChild(el);
                function css(href) {
                    return new Promise(function (resolve, reject) {
                        var link = document.createElement('link');
                        link.rel = 'stylesheet'; link.type = 'text/css';
                        link.onerror = link.onload = function (e) {
                            link.onerror = link.onload = null;
                            if (e.type === 'load') resolve(); else { link.parentNode.removeChild(link); reject(new Error('CSS chunk failed')); }
                        };
                        link.href = href;
                        document.head.appendChild(link);
                    });
                }
                css('plugin.css').then(function () {
                    log.push('loaded ' + getComputedStyle(el).color + ' ' + document.styleSheets.length);
                    return css('missing.css');
                }).catch(function (e) { log.push(e.message); });
                log.push('sync');");
            Assert.Equal("sync,loaded rgb(1, 2, 3) 1,CSS chunk failed", page.Eval("log.join()"));
            Assert.Equal(new[] { "https://example.test/app/plugin.css", "https://example.test/app/missing.css" }, page.StylesheetLoads);

            // A second link to a sheet that's already here still fires load, without downloading again
            page.Run("var again = document.createElement('link'); again.rel = 'stylesheet'; again.onload = function () { log.push('again'); }; again.href = 'plugin.css'; document.head.appendChild(again);");
            Assert.Equal("again", page.Eval("log[log.length - 1]"));
            Assert.Equal(2, page.StylesheetLoads.Count);
        }

        [Fact]
        public void Sizes_of_nested_inline_elements_finish()
        {
            // Measuring a span in a span used to recurse until the stack overflowed (Jellyfin's home page crashed)
            var page = new DomTestPage("<!DOCTYPE html><html><head><style>.card { display: inline-block; padding: 4px; }</style></head><body>" +
                "<div style='width: 400px'><span id='outer'>ab <span id='inner'>cdef</span> <a class='card'><span>x</span><b><i>deep</i></b></a></span></div></body></html>");
            Assert.Equal("true|true|true", page.Eval(@"
                var o = document.getElementById('outer').getBoundingClientRect();
                var i = document.getElementById('inner').getBoundingClientRect();
                var c = document.querySelector('.card');
                (o.width > i.width && i.width > 0) + '|' + (c.offsetWidth > 8) + '|' + (c.querySelector('i').offsetWidth > 0)"));
        }

        [Fact]
        public void Writing_the_same_value_again_doesnt_redraw_the_page()
        {
            // Apps rewrite unchanged attributes and text from animation loops; redrawing for that kept the CPU busy
            var page = new DomTestPage("<!DOCTYPE html><html><body><div id='d' class='a'>hi</div></body></html>");
            page.Run("var d = document.getElementById('d');");
            page.Dom.TakeUpdate();
            page.Run("d.className = 'a'; d.setAttribute('class', 'a'); d.firstChild.data = 'hi';");
            Assert.False(page.Dom.HasPendingUpdate);
            page.Run("d.className = 'b';");
            Assert.True(page.Dom.HasPendingUpdate);
        }
    }
}
