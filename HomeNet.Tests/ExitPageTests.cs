using System.Text;
using HomeNet.Parsing;
using HomeNet.Scripting.Web;

namespace HomeNet.Tests
{
    // The hand-made pages in testpages/, loaded from disk, their scripts run, and then clicked and typed into the
    // way the UI does it (PageDom.Ui*). Milestone 5: counter, todo list, custom element. Milestone 6: web APIs.
    public class ExitPageTests
    {
        private static string PagePath(string fileName) => Path.Combine(AppContext.BaseDirectory, "testpages", fileName);

        private static DomTestPage Load(string fileName, Func<ScriptHttpRequest, ScriptHttpResponse>? server = null)
        {
            var page = new DomTestPage(File.ReadAllText(PagePath(fileName))) { Server = server };
            page.RunPageScripts();
            page.AssertNoErrors();
            return page;
        }

        private static string Text(DomTestPage page, string selector) => page.Find(selector).GetTextContent();

        [Fact]
        public void Counter_page_counts_clicks()
        {
            var page = Load("m5-counter.html");
            Assert.Equal("0", Text(page, "#count"));
            Assert.Equal("Counter: 0", page.Dom.GetTitle());

            page.User(dom => dom.UiClick(page.Find("#inc")));
            page.User(dom => dom.UiClick(page.Find("#inc")));
            page.User(dom => dom.UiClick(page.Find("#dec")));
            Assert.Equal("1", Text(page, "#count"));
            Assert.Equal("3 changes, last: -1", Text(page, "#history"));

            page.User(dom => dom.UiClick(page.Find("#add10").Children[0]));
            Assert.Equal("11", Text(page, "#count"));
            Assert.Contains("big", page.Find("#count").GetAttribute("class"));

            page.User(dom => dom.UiClick(page.Find("#reset")));
            for (int i = 0; i < 2; i++) page.User(dom => dom.UiClick(page.Find("#dec")));
            Assert.Equal("-2", Text(page, "#count"));
            Assert.Equal("count negative", page.Find("#count").GetAttribute("class"));
            Assert.Equal("Counter: -2", page.Dom.TakeUpdate().Title);
            page.AssertNoErrors();
        }

        [Fact]
        public void Todo_page_adds_completes_filters_and_removes()
        {
            var page = Load("m5-todo.html");
            Assert.Equal("0 items left", Text(page, "#left"));
            Assert.False(page.Find("#empty").HasAttribute("hidden"));

            // Type and press Enter, then type and click Add
            AddTodo(page, "Buy milk", enter: true);
            AddTodo(page, "Write tests", enter: false);
            Assert.Equal("2 items left", Text(page, "#left"));
            Assert.Equal(new[] { "Buy milk", "Write tests" }, Rows(page));
            Assert.Equal("", page.Find("#text").FormValue);
            Assert.True(page.Find("#empty").HasAttribute("hidden"));
            Assert.Empty(page.Submissions);

            // Tick the first one: the UI already shows the box checked, then the page re-renders the row
            page.User(dom => dom.UiToggle(page.Find("#list li input"), true));
            Assert.Equal("1 item left", Text(page, "#left"));
            Assert.Equal("done", page.Find("#list li").GetAttribute("class"));
            Assert.True(page.Find("#list li input").FormChecked);

            // Filters are hash links
            page.User(dom => dom.UiClick(page.Find("a[data-filter=active]")));
            Assert.Equal(new[] { "Write tests" }, Rows(page));
            page.User(dom => dom.UiClick(page.Find("a[data-filter=done]")));
            Assert.Equal(new[] { "Buy milk" }, Rows(page));
            page.User(dom => dom.UiClick(page.Find("a[data-filter=all]")));
            Assert.Equal(2, Rows(page).Length);
            Assert.Empty(page.Navigations);

            page.User(dom => dom.UiClick(page.Find("#clear")));
            Assert.Equal(new[] { "Write tests" }, Rows(page));
            page.User(dom => dom.UiClick(page.Find("#list .remove")));
            Assert.Empty(Rows(page));
            Assert.False(page.Find("#empty").HasAttribute("hidden"));
            page.AssertNoErrors();
        }

        private static void AddTodo(DomTestPage page, string text, bool enter)
        {
            DomNode input = page.Find("#text");
            page.User(dom => dom.UiFocus(input, true));
            page.User(dom => dom.UiInput(input, text));
            if (enter) page.User(dom => dom.UiKey(input, "keydown", "Enter", "Enter", 13, DomKeyModifiers.None));
            else page.User(dom => dom.UiClick(page.Find("#new-todo button")));
        }

        private static string[] Rows(DomTestPage page) =>
            page.Dom.QuerySelectorAll(page.Dom.Document, "#list li span").Select(s => s.GetTextContent()).ToArray();

        [Fact]
        public void Custom_element_page_upgrades_creates_rates_and_removes()
        {
            var page = Load("m5-custom-element.html");
            Assert.Equal("Coffee: ★★☆☆☆ (2/5)", Text(page, "#first"));
            Assert.StartsWith("connected: Coffee\nstar-rating is defined\n", Text(page, "#log"));

            // Click the fourth star (a text node inside the span, like a real click lands)
            DomNode fourth = page.Dom.QuerySelectorAll(page.Dom.Document, "#first .star")[3];
            page.User(dom => dom.UiClick(fourth.Children[0]));
            Assert.Equal("4", page.Find("#first").GetAttribute("value"));
            Assert.Equal("Coffee: ★★★★☆ (4/5)", Text(page, "#first"));
            Assert.EndsWith("rated Coffee: 4\n", Text(page, "#log"));

            page.User(dom => dom.UiClick(page.Find("#add")));
            page.User(dom => dom.UiClick(page.Find("#add")));
            Assert.Equal("Tea 1: ★★★☆☆ (3/5)Cake 2: ★★★☆☆ (3/5)", Text(page, "#more"));
            Assert.Equal("true", page.Eval("document.querySelector('#more star-rating').constructor === customElements.get('star-rating')"));

            page.User(dom => dom.UiClick(page.Find("#remove")));
            Assert.EndsWith("connected: Cake 2\ndisconnected: Cake 2\n", Text(page, "#log"));
            Assert.Single(page.Dom.QuerySelectorAll(page.Dom.Document, "#more star-rating"));
            page.AssertNoErrors();
        }

        // Serves the files next to the test page, like HomeNet does for a page opened from disk
        private static ScriptHttpResponse ServeTestFile(ScriptHttpRequest request)
        {
            string path = PagePath(Path.GetFileName(request.Url.AbsolutePath));
            if (!File.Exists(path)) throw new ScriptNetworkException(ScriptNetworkErrorKind.Network, "not found: " + request.Url);
            return new ScriptHttpResponse
            {
                Status = 200,
                StatusText = "OK",
                Url = request.Url,
                Headers = new() { new("content-type", "application/json") },
                Body = File.ReadAllBytes(path)
            };
        }

        [Fact]
        public void Web_api_page_passes_its_checks_and_works_by_hand()
        {
            var page = Load("m6-web-apis.html", ServeTestFile);
            string[] results = page.Dom.QuerySelectorAll(page.Dom.Document, "#results li").Select(li => li.GetTextContent()).ToArray();
            Assert.True(results.Length >= 11, string.Join("\n", results));
            Assert.All(results, line => Assert.StartsWith("PASS", line));

            // Remember me
            DomNode name = page.Find("#name");
            page.User(dom => dom.UiInput(name, "Lennert"));
            page.User(dom => dom.UiClick(page.Find("#login button")));
            Assert.Equal("Welcome back, Lennert!", Text(page, "#remembered"));
            Assert.Equal("Lennert", page.LocalStorage.GetItem("m6-name"));

            // Routing: two pushes, then Back
            page.User(dom => dom.UiClick(page.Find("a[data-view=users]")));
            page.User(dom => dom.UiClick(page.Find("a[data-view=about]")));
            Assert.StartsWith("About:", Text(page, "#view"));
            Assert.Equal(2, page.HistoryChanges.Count);
            var (usersUrl, _, usersState) = page.HistoryChanges[0];
            page.PopState(usersUrl, usersState);
            Assert.StartsWith("Users:", Text(page, "#view"));
            Assert.Equal("3", Text(page, "#changes"));
            Assert.Empty(page.Navigations);

            // matchMedia
            Assert.Contains("wide", Text(page, "#media"));
            page.Resize(600, 700);
            Assert.Equal("matchMedia says: narrow (600 x 700)", Text(page, "#media"));

            // CSSOM
            page.User(dom => dom.UiClick(page.Find("#restyle")));
            Assert.Equal("rgb(41, 128, 185)", page.Eval("getComputedStyle(document.querySelector('h2')).color"));
            page.AssertNoErrors();
        }
    }
}
