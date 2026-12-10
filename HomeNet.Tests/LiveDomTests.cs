using HomeNet.Parsing;

namespace HomeNet.Tests
{
    public class LiveDomTests
    {
        [Fact]
        public void Document_has_html_head_and_body_even_when_the_markup_leaves_them_out()
        {
            var page = new DomTestPage("<title>T</title><p id=a>Hello</p>");
            Assert.Equal("HTML HEAD BODY", page.Eval("[document.documentElement.tagName, document.head.tagName, document.body.tagName].join(' ')"));
            Assert.Equal("TITLE", page.Eval("document.head.firstElementChild.tagName"));
            Assert.Equal("P", page.Eval("document.body.firstElementChild.tagName"));
            Assert.Equal("T", page.Eval("document.title"));
        }

        [Fact]
        public void Interfaces_follow_the_browser_hierarchy()
        {
            var page = new DomTestPage();
            Assert.Equal("true true true true true true", page.Eval(@"
                var d = document.createElement('div');
                [d instanceof HTMLDivElement, d instanceof HTMLElement, d instanceof Element, d instanceof Node,
                 d instanceof EventTarget, document instanceof Document].join(' ')"));
            Assert.Equal("[object HTMLDivElement] [object Text] [object HTMLDocument]", page.Eval(@"
                [Object.prototype.toString.call(d), Object.prototype.toString.call(document.createTextNode('x')),
                 Object.prototype.toString.call(document)].join(' ')"));
            Assert.Equal("HTMLUnknownElement HTMLElement HTMLInputElement", page.Eval(@"
                [document.createElement('blah').constructor.name, document.createElement('x-foo').constructor.name,
                 document.createElement('INPUT').constructor.name].join(' ')"));
            Assert.Equal("TypeError", page.Eval("try { new HTMLDivElement(); } catch (e) { e.name }"));
            Assert.Equal("1 3 8 9 11", page.Eval(@"[Node.ELEMENT_NODE, document.createTextNode('').nodeType, document.createComment('').nodeType,
                document.nodeType, document.createDocumentFragment().nodeType].join(' ')"));
        }

        [Fact]
        public void Same_node_gives_the_same_object()
        {
            var page = new DomTestPage("<body><ul><li>a</li><li>b</li></ul></body>");
            Assert.Equal("true", page.Eval("document.querySelector('li') === document.body.firstChild.firstChild"));
            Assert.Equal("true", page.Eval("document.body.childNodes === document.body.childNodes"));
        }

        [Fact]
        public void Tree_mutations_and_traversal()
        {
            var page = new DomTestPage();
            Assert.Equal("<p>one</p><p>zero</p><span>two</span>", page.Eval(@"
                var b = document.body;
                var p1 = document.createElement('p'); p1.textContent = 'one';
                var p0 = document.createElement('p'); p0.appendChild(document.createTextNode('zero'));
                b.appendChild(p0);
                b.insertBefore(p1, p0);
                var s = document.createElement('span'); s.textContent = 'two';
                b.append(s);
                b.innerHTML"));
            Assert.Equal("P P SPAN|3|zero", page.Eval(@"
                Array.prototype.map.call(b.children, function (e) { return e.tagName; }).join(' ') + '|' + b.childElementCount + '|' +
                b.firstElementChild.nextElementSibling.textContent"));
            Assert.Equal("<p>one</p><em>x</em>", page.Eval(@"
                var em = document.createElement('em'); em.textContent = 'x';
                b.replaceChild(em, p0); s.remove(); b.innerHTML"));
            Assert.Equal("NotFoundError HierarchyRequestError", page.Eval(@"
                var a = '', c = '';
                try { b.removeChild(document.createElement('i')); } catch (e) { a = e.name; }
                try { em.appendChild(b); } catch (e) { c = e.name; }
                a + ' ' + c"));
            Assert.Equal("before<p>one</p>|<em>x</em>after|", page.Eval(@"
                em.before('|'); em.after('|');
                p1.before('before'); em.after('after');
                b.innerHTML"));
        }

        [Fact]
        public void Fragments_move_their_children()
        {
            var page = new DomTestPage();
            Assert.Equal("3 0 abc", page.Eval(@"
                var f = document.createDocumentFragment();
                ['a', 'b', 'c'].forEach(function (t) { var i = document.createElement('i'); i.textContent = t; f.appendChild(i); });
                document.body.appendChild(f);
                document.body.children.length + ' ' + f.childNodes.length + ' ' + document.body.textContent"));
        }

        [Fact]
        public void InnerHTML_parses_and_serializes()
        {
            var page = new DomTestPage();
            Assert.Equal("<div class=\"x\" data-id=\"7\"><b>bold</b> &amp; <br>text</div>", page.Eval(@"
                document.body.innerHTML = '<div class=x data-id=7><b>bold</b> &amp; <br>text</div>';
                document.body.innerHTML"));
            Assert.Equal("<p>a</p><div class=\"x\" data-id=\"7\"><b>bold</b> &amp; <br>text</div><p>z</p>", page.Eval(@"
                var div = document.querySelector('.x');
                div.insertAdjacentHTML('beforebegin', '<p>a</p>');
                div.insertAdjacentHTML('afterend', '<p>z</p>');
                document.body.innerHTML"));
            Assert.Equal("<section>new</section>", page.Eval(@"
                div.outerHTML = '<section>new</section>';
                document.body.children[1].outerHTML"));
            Assert.Equal("&lt;b&gt;", page.Eval("var t = document.createElement('div'); t.textContent = '<b>'; t.innerHTML"));
        }

        [Fact]
        public void Selectors_lists_scope_matches_and_closest()
        {
            var page = new DomTestPage(@"<body><ul id=list><li class='item a'>1</li><li class=item>2<span>s</span></li></ul><p class=a>p</p></body>");
            Assert.Equal("3", page.Eval("document.querySelectorAll('li, p').length"));
            Assert.Equal("2", page.Eval("document.querySelectorAll('#list > .item').length"));
            Assert.Equal("1", page.Eval("document.getElementById('list').querySelectorAll(':scope > li.a').length"));
            Assert.Equal("true false", page.Eval("var s = document.querySelector('span'); s.matches('li span') + ' ' + s.matches('p span')"));
            Assert.Equal("list", page.Eval("s.closest('ul').id"));
            Assert.Equal("null", page.Eval("String(s.closest('table'))"));
            Assert.Equal("0", page.Eval("document.querySelectorAll('li:hover').length"));
            Assert.Equal("SyntaxError", page.Eval("try { document.querySelector(''); } catch (e) { e.name }"));
        }

        [Fact]
        public void Live_collections_follow_changes()
        {
            var page = new DomTestPage("<body><p class=x>1</p></body>");
            Assert.Equal("1 2 3", page.Eval(@"
                var byClass = document.getElementsByClassName('x');
                var byTag = document.getElementsByTagName('p');
                var counts = [byClass.length];
                var p = document.createElement('p'); p.className = 'x'; document.body.appendChild(p);
                counts.push(byClass.length);
                document.body.appendChild(document.createElement('p'));
                counts.push(byTag.length);
                counts.join(' ')"));
            Assert.Equal("1", page.Eval("var q = document.querySelectorAll('p'); document.body.firstChild.remove(); q.length - byTag.length"));
            Assert.Equal("x", page.Eval("var out = []; for (var e of byClass) out.push(e.className); out.join()"));
        }

        [Fact]
        public void Attributes_classList_dataset_and_style()
        {
            var page = new DomTestPage();
            Assert.Equal("a c d|true|a c d", page.Eval(@"
                var e = document.createElement('div');
                e.classList.add('a', 'b', 'c');
                e.classList.remove('b');
                e.classList.toggle('d');
                e.classList + '|' + e.classList.contains('c') + '|' + e.getAttribute('class')"));
            Assert.Equal("42 data-user-id=42 userId", page.Eval(@"
                e.dataset.userId = 42;
                e.dataset.userId + ' data-user-id=' + e.getAttribute('data-user-id') + ' ' + Object.keys(e.dataset).join()"));
            Assert.Equal("color: red; margin-top: 4px;|red|4px", page.Eval(@"
                e.style.color = 'red';
                e.style.marginTop = '4px';
                e.getAttribute('style') + '|' + e.style.color + '|' + e.style.getPropertyValue('margin-top')"));
            Assert.Equal("margin-top: 4px;", page.Eval("e.style.removeProperty('color'); e.style.cssText"));
            Assert.Equal("true false|class,data-user-id,style", page.Eval(@"
                e.toggleAttribute('hidden') + ' ' + e.toggleAttribute('hidden') + '|' + e.getAttributeNames().sort().join()"));
            Assert.Equal("3 class", page.Eval("e.attributes.length + ' ' + e.attributes[0].name"));
        }

        [Fact]
        public void Events_capture_target_and_bubble_in_order()
        {
            var page = new DomTestPage("<body><div id=outer><button id=inner>x</button></div></body>");
            Assert.Equal("window-capture outer-capture inner inner-attr outer window", page.Eval(@"
                var log = [];
                var outer = document.getElementById('outer'), inner = document.getElementById('inner');
                window.addEventListener('ping', function () { log.push('window'); });
                window.addEventListener('ping', function () { log.push('window-capture'); }, true);
                outer.addEventListener('ping', function () { log.push('outer'); });
                outer.addEventListener('ping', function () { log.push('outer-capture'); }, { capture: true });
                inner.addEventListener('ping', function (e) { log.push('inner'); });
                inner.setAttribute('onping', 'log.push(""inner-attr"")');
                inner.dispatchEvent(new Event('ping', { bubbles: true }));
                log.join(' ')"));
            Assert.Equal("inner|false|outer", page.Eval(@"
                log = [];
                inner.removeAttribute('onping');
                inner.addEventListener('stop', function (e) { log.push('inner'); e.stopPropagation(); e.preventDefault(); });
                outer.addEventListener('stop', function () { log.push('outer'); });
                var result = inner.dispatchEvent(new Event('stop', { bubbles: true, cancelable: true }));
                var target = '';
                outer.addEventListener('t', function (e) { target = e.currentTarget.id; }, { once: true });
                inner.dispatchEvent(new CustomEvent('t', { bubbles: true }));
                inner.dispatchEvent(new CustomEvent('t', { bubbles: true }));
                log.join(' ') + '|' + result + '|' + target"));
        }

        [Fact]
        public void Listener_errors_are_reported_and_the_others_still_run()
        {
            var page = new DomTestPage();
            Assert.Equal("second", page.Eval(@"
                var log = [];
                document.body.addEventListener('x', function () { throw new Error('boom'); });
                document.body.addEventListener('x', function () { log.push('second'); });
                document.body.dispatchEvent(new Event('x'));
                log.join()"));
            Assert.Single(page.Errors);
            Assert.Contains("boom", page.Errors[0]);
        }

        [Fact]
        public void DOMContentLoaded_reaches_window_listeners()
        {
            var page = new DomTestPage("<body><script>var seen = []; window.addEventListener('DOMContentLoaded', function () { seen.push('window'); }); document.addEventListener('DOMContentLoaded', function () { seen.push('document:' + document.readyState); }); window.onload = function () { seen.push('load'); };</script></body>");
            page.RunPageScripts();
            Assert.Equal("document:interactive,window,load", page.Eval("seen.join()"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Click_toggles_checkboxes_and_fires_input_and_change()
        {
            var page = new DomTestPage("<body><input type=checkbox id=c><label for=c id=l>Label</label></body>");
            Assert.Equal("click:true input change|true", page.Eval(@"
                var log = [], c = document.getElementById('c');
                c.addEventListener('click', function () { log.push('click:' + c.checked); });
                c.addEventListener('input', function () { log.push('input'); });
                c.addEventListener('change', function () { log.push('change'); });
                c.click();
                log.join(' ') + '|' + c.checked"));
            Assert.Equal("true", page.Eval("c.onclick = function (e) { e.preventDefault(); }; c.click(); String(c.checked)"));
            Assert.Equal("false", page.Eval("c.onclick = null; document.getElementById('l').click(); String(c.checked)"));
        }

        [Fact]
        public void Radio_buttons_in_a_group_uncheck_each_other()
        {
            var page = new DomTestPage("<body><form><input type=radio name=r value=1 checked><input type=radio name=r value=2></form></body>");
            Assert.Equal("false true", page.Eval("var r = document.querySelectorAll('input'); r[1].checked = true; r[0].checked + ' ' + r[1].checked"));
        }

        [Fact]
        public void Link_clicks_navigate_unless_cancelled_and_hash_links_fire_hashchange()
        {
            var page = new DomTestPage("<body><a id=a href='/other?x=1'>a</a><a id=h href='#section'>h</a></body>");
            page.Run("document.getElementById('a').click();");
            Assert.Equal(new[] { "https://example.test/other?x=1" }, page.Navigations);

            page.Run("document.getElementById('a').addEventListener('click', function (e) { e.preventDefault(); }); document.getElementById('a').click();");
            Assert.Single(page.Navigations);

            page.Run(@"
                var changed = '';
                window.addEventListener('hashchange', function (e) { changed = location.hash + ' ' + e.newURL; });
                document.getElementById('h').click();");
            Assert.Equal("#section https://example.test/app/index.html#section", page.Eval("changed"));
            Assert.Single(page.Navigations);
        }

        [Fact]
        public void Submit_button_submits_the_form_with_its_fields()
        {
            var page = new DomTestPage(@"<body><form action='/login' method=post>
                <input name=user value=anna><input type=password name=pw><input type=checkbox name=keep checked>
                <select name=lang><option>en</option><option value=nb selected>Norsk</option></select>
                <textarea name=note>hi</textarea><button name=go value=1>Go</button></form></body>");
            page.Run("document.querySelector('[name=pw]').value = 'secret'; document.querySelector('button').click();");
            var submission = Assert.Single(page.Submissions);
            Assert.Equal("https://example.test/login", submission.Url);
            Assert.Equal("POST", submission.Method);
            Assert.Equal("anna", submission.Fields!["user"]);
            Assert.Equal("secret", submission.Fields["pw"]);
            Assert.Equal("on", submission.Fields["keep"]);
            Assert.Equal("nb", submission.Fields["lang"]);
            Assert.Equal("hi", submission.Fields["note"]);
            Assert.Equal("1", submission.Fields["go"]);
        }

        [Fact]
        public void Submit_listener_can_stop_the_submission()
        {
            var page = new DomTestPage("<body><form action='/search'><input name=q value='a b'><input type=submit></form></body>");
            page.Run("var n = 0; document.forms[0].addEventListener('submit', function (e) { n++; e.preventDefault(); }); document.querySelector('[type=submit]').click();");
            Assert.Empty(page.Submissions);
            Assert.Equal("1", page.Eval("n"));
            page.Run("document.forms[0].submit();");
            Assert.Equal("https://example.test/search?q=a%20b", Assert.Single(page.Submissions).Url);
        }

        [Fact]
        public void Form_control_values_and_selects()
        {
            var page = new DomTestPage("<body><input id=t value=start><select id=s><option value=a>A</option><option value=b>B</option></select><textarea id=ta>\nline</textarea></body>");
            Assert.Equal("start|typed|start", page.Eval(@"
                var t = document.getElementById('t'), before = t.value;
                t.value = 'typed';
                before + '|' + t.value + '|' + t.defaultValue"));
            Assert.Equal("a 0|b 1|b", page.Eval(@"
                var s = document.getElementById('s'), out = [s.value + ' ' + s.selectedIndex];
                s.value = 'b'; out.push(s.value + ' ' + s.selectedIndex);
                out.push(s.options[s.selectedIndex].value);
                out.join('|')"));
            Assert.Equal("line", page.Eval("document.getElementById('ta').value"));
        }

        [Fact]
        public void User_typing_and_enter_reach_the_page()
        {
            var page = new DomTestPage("<body><form action='/go'><input id=q name=q></form></body>");
            page.Run(@"var log = [];
                var q = document.getElementById('q');
                q.addEventListener('input', function () { log.push('input:' + q.value); });
                q.addEventListener('keydown', function (e) { log.push('keydown:' + e.key + ':' + e.keyCode); });
                document.forms[0].addEventListener('submit', function (e) { log.push('submit'); e.preventDefault(); });");
            DomNode input = page.Find("#q");
            page.User(dom => dom.UiInput(input, "hello"));
            page.User(dom => dom.UiKey(input, "keydown", "Enter", "Enter", 13, DomKeyModifiers.None));
            Assert.Equal("input:hello,keydown:Enter:13,submit", page.Eval("log.join()"));
            Assert.Empty(page.Submissions);
        }

        [Fact]
        public void User_clicks_on_text_go_to_the_element_and_bubble()
        {
            var page = new DomTestPage("<body><div id=card><span>Title</span></div></body>");
            page.Run("var log = []; document.getElementById('card').addEventListener('click', function (e) { log.push(e.target.tagName + ' ' + e.type); }); document.addEventListener('mousedown', function () { log.push('down'); });");
            DomNode text = page.Find("span").Children[0];
            page.User(dom => dom.UiClick(text));
            Assert.Equal("down,SPAN click", page.Eval("log.join()"));
        }

        [Fact]
        public void User_toggle_keeps_the_state_the_control_already_shows()
        {
            var page = new DomTestPage("<body><input type=checkbox id=c></body>");
            page.Run("var log = []; document.getElementById('c').addEventListener('change', function (e) { log.push(e.target.checked); });");
            page.User(dom => dom.UiToggle(page.Find("#c"), true));
            Assert.Equal("true", page.Eval("log.join()"));
            Assert.True(page.Find("#c").FormChecked);
        }

        [Fact]
        public void Mutation_observer_reports_changes_after_the_task()
        {
            var page = new DomTestPage("<body><div id=root><p>text</p></div></body>");
            Assert.Equal("", page.Eval(@"
                var out = [];
                var root = document.getElementById('root');
                var observer = new MutationObserver(function (records) {
                    records.forEach(function (r) {
                        if (r.type === 'childList') out.push('childList:' + r.addedNodes.length + ':' + r.removedNodes.length);
                        else if (r.type === 'attributes') out.push('attributes:' + r.attributeName + ':' + r.oldValue);
                        else out.push('characterData:' + r.oldValue);
                    });
                });
                observer.observe(root, { childList: true, attributes: true, attributeOldValue: true, characterData: true, characterDataOldValue: true, subtree: true });
                root.appendChild(document.createElement('i'));
                root.className = 'x';
                root.firstChild.firstChild.data = 'changed';
                root.lastChild.remove();
                var sync = out.length === 0 ? 'sync' : 'early';
                setTimeout(function () { window.result = sync + '|' + out.join(' '); });
                ''"));
            Assert.Equal("sync|childList:1:0 attributes:class:null characterData:text childList:0:1", page.Eval("result"));
            Assert.Equal("0", page.Eval("observer.disconnect(); out = []; root.appendChild(document.createElement('b')); out.length"));
        }

        [Fact]
        public void Custom_elements_upgrade_and_get_their_callbacks()
        {
            var page = new DomTestPage("<body><x-greet name=Ann></x-greet></body>");
            Assert.Equal("constructed attr:name::Ann connected", page.Eval(@"
                var log = [];
                function XGreet() {
                    var self = Reflect.construct(HTMLElement, [], XGreet);
                    log.push('constructed');
                    return self;
                }
                XGreet.prototype = Object.create(HTMLElement.prototype);
                XGreet.prototype.constructor = XGreet;
                XGreet.observedAttributes = ['name'];
                XGreet.prototype.connectedCallback = function () { log.push('connected'); this.textContent = 'Hello ' + this.getAttribute('name'); };
                XGreet.prototype.disconnectedCallback = function () { log.push('disconnected'); };
                XGreet.prototype.attributeChangedCallback = function (n, o, v) { log.push('attr:' + n + ':' + (o || '') + ':' + v); };
                customElements.define('x-greet', XGreet);
                log.join(' ')"));
            Assert.Equal("Hello Ann|true", page.Eval("var g = document.querySelector('x-greet'); g.textContent + '|' + (g instanceof XGreet)"));
            Assert.Equal("attr:name:Ann:Bo disconnected", page.Eval("log = []; g.setAttribute('name', 'Bo'); g.remove(); log.join(' ')"));
            Assert.Equal("constructed|true|constructed constructed connected", page.Eval(@"
                log = [];
                var made = document.createElement('x-greet');
                var first = log.join(' ');
                var viaNew = new XGreet();
                document.body.appendChild(made);
                first + '|' + (viaNew instanceof XGreet) + '|' + log.join(' ')"));
            Assert.Equal("true", page.Eval("customElements.get('x-greet') === XGreet"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Legacy_registerElement_still_works()
        {
            var page = new DomTestPage("<body><button is=fancy-button>b</button></body>");
            Assert.Equal("created attached|fancy", page.Eval(@"
                var log = [];
                var proto = Object.create(HTMLButtonElement.prototype);
                proto.createdCallback = function () { log.push('created'); this.classList.add('fancy'); };
                proto.attachedCallback = function () { log.push('attached'); };
                document.registerElement('fancy-button', { prototype: proto, extends: 'button' });
                log.join(' ') + '|' + document.querySelector('button').className"));
        }

        [Fact]
        public void Inserted_scripts_run_but_innerHTML_scripts_do_not()
        {
            var page = new DomTestPage();
            page.ScriptFiles["https://example.test/app/chunk.js"] = "window.chunk = document.currentScript.getAttribute('data-name');";
            Assert.Equal("inline:true|undefined", page.Eval(@"
                var s = document.createElement('script');
                s.textContent = 'window.ran = ""inline:"" + (document.currentScript === s);';
                document.head.appendChild(s);
                document.body.innerHTML = '<script>window.bad = 1<\/script>';
                window.ran + '|' + typeof window.bad"));
            Assert.Equal("main|loaded", page.Eval(@"
                var c = document.createElement('script');
                c.src = 'chunk.js';
                c.setAttribute('data-name', 'main');
                c.onload = function () { window.loaded = 'loaded'; };
                document.head.appendChild(c);
                ''") + page.Eval("window.chunk + '|' + window.loaded"));
            page.AssertNoErrors();
        }

        [Fact]
        public void Changes_produce_a_snapshot_for_the_ui()
        {
            var page = new DomTestPage("<body><p id=p>old</p></body>");
            Assert.False(page.Dom.HasPendingUpdate);
            page.Run("document.getElementById('p').textContent = 'new';");
            Assert.True(page.Dom.HasPendingUpdate);
            var update = page.Dom.TakeUpdate();
            Assert.False(page.Dom.HasPendingUpdate);
            Assert.NotNull(update.Document);
            Assert.False(update.StylesChanged);
            DomNode p = update.Document!.Descendants().First(n => n.IsElement && n.TagName == "p");
            Assert.Equal("new", p.GetTextContent());
            Assert.Same(page.Find("#p"), p.ScriptNode);
            Assert.NotSame(page.Find("#p"), p);

            page.Run("var st = document.createElement('style'); st.textContent = 'p { color: red }'; document.head.appendChild(st);");
            Assert.True(page.Dom.TakeUpdate().StylesChanged);

            // Detached trees don't need a render
            page.Run("var d = document.createElement('div'); d.innerHTML = '<b>x</b>';");
            Assert.False(page.Dom.HasPendingUpdate);
        }

        [Fact]
        public void Snapshots_leave_comments_out_and_title_follows_the_document()
        {
            var page = new DomTestPage();
            page.Run("document.body.appendChild(document.createComment('c')); document.title = 'New title';");
            var update = page.Dom.TakeUpdate();
            Assert.DoesNotContain(update.Document!.Descendants(), n => n.IsComment);
            Assert.Equal("New title", update.Title);
        }

        [Fact]
        public void Template_content_clone_and_import()
        {
            var page = new DomTestPage("<body><template id=t><li class=row>Row</li></template><ul></ul></body>");
            Assert.Equal("0 1|<li class=\"row\">Row</li><li class=\"row\">Row</li>", page.Eval(@"
                var t = document.getElementById('t');
                var ul = document.querySelector('ul');
                ul.appendChild(t.content.cloneNode(true));
                ul.appendChild(document.importNode(t.content, true));
                t.childNodes.length + ' ' + t.content.childNodes.length + '|' + ul.innerHTML"));
        }

        [Fact]
        public void Detached_documents_and_parsers()
        {
            var page = new DomTestPage();
            Assert.Equal("Doc|P|1", page.Eval(@"
                var doc = document.implementation.createHTMLDocument('Doc');
                doc.body.innerHTML = '<p>x</p>';
                var parsed = new DOMParser().parseFromString('<div><p>a</p></div>', 'text/html');
                doc.title + '|' + doc.body.firstChild.tagName + '|' + parsed.querySelectorAll('p').length"));
            Assert.Equal("false", page.Eval("String(doc.body.isConnected)"));
        }

        [Fact]
        public void TreeWalker_visits_in_document_order()
        {
            var page = new DomTestPage("<body><div id=r><a>1</a><b><i>2</i></b><u>3</u></div></body>");
            Assert.Equal("A B I U", page.Eval(@"
                var w = document.createTreeWalker(document.getElementById('r'), NodeFilter.SHOW_ELEMENT);
                var out = [];
                while (w.nextNode()) out.push(w.currentNode.tagName);
                out.join(' ')"));
        }

        [Fact]
        public void Focus_tracks_the_active_element_and_fires_events()
        {
            var page = new DomTestPage("<body><input id=a><input id=b><div id=d>x</div></body>");
            Assert.Equal("focus:a blur:a focus:b blur:b|b|BODY", page.Eval(@"
                var log = [];
                ['a', 'b'].forEach(function (id) {
                    var e = document.getElementById(id);
                    e.addEventListener('focus', function () { log.push('focus:' + id); });
                    e.addEventListener('blur', function () { log.push('blur:' + id); });
                });
                document.getElementById('a').focus();
                document.getElementById('b').focus();
                document.getElementById('d').focus();
                var active = document.activeElement.id;
                document.getElementById('b').blur();
                log.join(' ') + '|' + active + '|' + document.activeElement.tagName"));
            Assert.NotNull(page.Dom.TakeUpdate().Focus);
        }

        [Fact]
        public void Svg_elements_get_the_svg_namespace()
        {
            var page = new DomTestPage("<body><svg viewBox='0 0 10 10'><circle r=4></circle></svg></body>");
            Assert.Equal("http://www.w3.org/2000/svg SVGGraphicsElement SVGSVGElement", page.Eval(@"
                var c = document.querySelector('circle');
                [c.namespaceURI, c.constructor.name, c.ownerSVGElement.constructor.name].join(' ')"));
            Assert.Equal("linearGradient true", page.Eval(@"
                var g = document.createElementNS('http://www.w3.org/2000/svg', 'linearGradient');
                g.tagName + ' ' + (g instanceof SVGElement)"));
        }

        [Fact]
        public void Document_write_during_loading_inserts_after_the_script()
        {
            var page = new DomTestPage("<body><p>a</p><script>document.write('<b>written</b>')</script><p>z</p></body>");
            page.RunPageScripts();
            Assert.Equal("P SCRIPT B P", page.Eval("Array.prototype.map.call(document.body.children, function (e) { return e.tagName; }).join(' ')"));
        }

        [Fact]
        public void Console_shows_elements_as_markup()
        {
            var page = new DomTestPage("<body><div id=x class=y>hi</div></body>");
            page.Run("console.log(document.getElementById('x'));");
            Assert.Equal("<div id=\"x\" class=\"y\">…</div>", page.Console.Last());
        }

        [Fact]
        public void New_images_fire_load_or_error_once_their_src_is_set()
        {
            var page = new DomTestPage();
            page.MissingImages.Add("https://example.test/app/missing.png");
            Assert.Equal("load:https://example.test/app/poster.jpg error onload", page.Eval(@"
                var log = [];
                var a = new Image();
                a.addEventListener('load', function () { log.push('load:' + a.src); });
                a.src = 'poster.jpg';
                var b = document.createElement('img');
                b.onerror = function () { log.push('error'); };
                b.setAttribute('src', 'missing.png');
                var c = new Image();
                c.onload = function () { log.push('onload'); };
                c.src = 'first.png';
                c.src = 'second.png';
                window.__images = log;
                'started'") == "started" ? page.Eval("__images.join(' ')") : "not started");
            Assert.Equal(4, page.ImageLoads.Count);
        }
    }
}
