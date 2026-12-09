using static HomeScript.Tests.TestHelpers;

namespace HomeScript.Tests
{
    public class ParserExpressionTests
    {
        [Theory]
        [InlineData("1 + 2 * 3", "(+ 1 (* 2 3))")]
        [InlineData("(1 + 2) * 3", "(* (+ 1 2) 3)")]
        [InlineData("a - b - c", "(- (- a b) c)")]
        [InlineData("2 ** 3 ** 2", "(** 2 (** 3 2))")]
        [InlineData("a < b == c > d", "(== (< a b) (> c d))")]
        [InlineData("a & b | c ^ d", "(| (& a b) (^ c d))")]
        [InlineData("a << 1 + 2", "(<< a (+ 1 2))")]
        [InlineData("a || b && c", "(|| a (&& b c))")]
        [InlineData("a ?? b", "(?? a b)")]
        [InlineData("x in o && y instanceof Y", "(&& (in x o) (instanceof y Y))")]
        public void Respects_precedence_and_associativity(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Theory]
        [InlineData("a = b = c", "(= a (= b c))")]
        [InlineData("a += 1", "(+= a 1)")]
        [InlineData("a.b ??= c", "(??= (. a b) c)")]
        [InlineData("a[i] >>>= 2", "(>>>= ([] a i) 2)")]
        public void Parses_assignment_right_associative(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Theory]
        [InlineData("!a", "(! a)")]
        [InlineData("-x ** 2", "(** (- x) 2)")]
        [InlineData("typeof x === 'string'", "(=== (typeof x) \"string\")")]
        [InlineData("delete o.p", "(delete (. o p))")]
        [InlineData("void 0", "(void 0)")]
        [InlineData("++i", "(prefix++ i)")]
        [InlineData("i--", "(postfix-- i)")]
        [InlineData("- -x", "(- (- x))")]
        public void Parses_unary_and_update(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Fact]
        public void Parses_conditional_nested_in_alternate()
        {
            Assert.Equal("(? a b (? c d e))", Expr("a ? b : c ? d : e"));
        }

        [Fact]
        public void Parses_sequence()
        {
            Assert.Equal("(seq a b c)", Expr("a, b, c"));
        }

        [Theory]
        [InlineData("a.b.c", "(. (. a b) c)")]
        [InlineData("a[0][k]", "([] ([] a 0) k)")]
        [InlineData("f(1, g(2))", "(call f 1 (call g 2))")]
        [InlineData("obj.method().prop", "(. (call (. obj method)) prop)")]
        [InlineData("o.default.class", "(. (. o default) class)")]
        [InlineData("f(...args, 1)", "(call f (... args) 1)")]
        public void Parses_member_and_call_chains(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Theory]
        [InlineData("new Foo", "(new Foo)")]
        [InlineData("new Foo(1, 2)", "(new Foo 1 2)")]
        [InlineData("new a.b.C()", "(new (. (. a b) C))")]
        [InlineData("new Foo().bar", "(. (new Foo) bar)")]
        [InlineData("new new X()()", "(new (new X))")]
        public void Parses_new(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Theory]
        [InlineData("a?.b", "(chain (.? a b))")]
        [InlineData("a?.[0]", "(chain ([]? a 0))")]
        [InlineData("f?.(x)", "(chain (call? f x))")]
        [InlineData("a?.b.c()", "(chain (call (. (.? a b) c)))")]
        public void Parses_optional_chaining(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Theory]
        [InlineData("[]", "(array)")]
        [InlineData("[1, 'two', [3]]", "(array 1 \"two\" (array 3))")]
        [InlineData("[1, , 3]", "(array 1 <hole> 3)")]
        [InlineData("[1, 2, ]", "(array 1 2)")]
        [InlineData("[...a, b]", "(array (... a) b)")]
        public void Parses_array_literals(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Fact]
        public void Parses_object_literal_forms()
        {
            string ast = Expr("({ a: 1, 'b': 2, 3: c, [k]: 4, d, m(x) { return x }, get g() { return 1 }, set s(v) {}, ...rest, get: 5, set() {} })");
            Assert.Equal(
                "(object (prop a 1) (prop \"b\" 2) (prop 3 c) (prop (computed k) 4) (shorthand d) " +
                "(method m (function (params x) (block (return x)))) (get g (function (params) (block (return 1)))) " +
                "(set s (function (params v) (block))) (... rest) (prop get 5) (method set (function (params) (block))))",
                ast);
        }

        [Theory]
        [InlineData("x => x * 2", "(arrow (params x) (* x 2))")]
        [InlineData("() => {}", "(arrow (params) (block))")]
        [InlineData("(a, b = 1, ...c) => a", "(arrow (params a (= b 1) ...c) a)")]
        [InlineData("a => b => a + b", "(arrow (params a) (arrow (params b) (+ a b)))")]
        [InlineData("() => ({})", "(arrow (params) (object))")]
        public void Parses_arrow_functions(string source, string expected)
        {
            Assert.Equal(expected, Expr(source));
        }

        [Fact]
        public void Parenthesised_expression_followed_by_call_is_not_an_arrow()
        {
            Assert.Equal("(call (+ a b) c)", Expr("(a + b)(c)"));
        }

        [Fact]
        public void Parses_function_expressions_named_and_anonymous()
        {
            Assert.Equal("(function (params a) (block (return a)))", Expr("(function (a) { return a; })"));
            Assert.Equal("(call (function fact (params n) (block)) 5)", Expr("(function fact(n) {})(5)"));
        }

        [Fact]
        public void Parses_templates_and_tagged_templates()
        {
            Assert.Equal("(template \"plain\")", Expr("`plain`"));
            Assert.Equal("(template \"a\" (+ 1 2) \"b\" c \"\")", Expr("`a${1 + 2}b${c}`"));
            Assert.Equal("(tagged html (template \"<p>\" x \"</p>\"))", Expr("html`<p>${x}</p>`"));
        }

        [Fact]
        public void Template_element_keeps_raw_text()
        {
            var result = HomeScript.Syntax.Parser.Parse("`a\\nb`");
            var stmt = (HomeScript.Syntax.ExpressionStatement)result.Program.Body[0];
            var template = (HomeScript.Syntax.TemplateLiteral)stmt.Expression;
            Assert.Equal("a\nb", template.Quasis[0].Cooked);
            Assert.Equal("a\\nb", template.Quasis[0].Raw);
        }

        [Fact]
        public void Parses_literals()
        {
            Assert.Equal("(array 1.5 \"s\" true false null this /re/gi)", Expr("[1.5, 's', true, false, null, this, /re/gi]"));
        }
    }
}
