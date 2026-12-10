using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HomeNet.Parsing;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Dom
{
    // NodeList and HTMLCollection: array-like objects whose indices are the nodes. A live collection
    // (childNodes, children, getElementsByTagName) recomputes its items when the DOM has changed since it last looked.
    internal sealed class DomCollection : JsObject
    {
        private readonly PageDom _dom;
        private readonly Func<List<DomNode>> _compute;
        private readonly string _className;
        private List<DomNode> _items;
        private long _version = -1;

        public DomCollection(JsObject prototype, PageDom dom, string className, Func<List<DomNode>> compute) : base(prototype)
        {
            _dom = dom;
            _compute = compute;
            _className = className;
        }

        // A static list (querySelectorAll)
        public DomCollection(JsObject prototype, PageDom dom, string className, List<DomNode> items) : base(prototype)
        {
            _dom = dom;
            _items = items;
            _className = className;
        }

        public override string ClassName => _className;

        public List<DomNode> Items
        {
            get
            {
                if (_compute != null && _version != _dom.Version)
                {
                    _items = _compute();
                    _version = _dom.Version;
                }
                return _items;
            }
        }

        public override PropertyDescriptor GetOwnProperty(string key)
        {
            if (TypeConverter.TryGetArrayIndex(key, out uint index))
            {
                List<DomNode> items = Items;
                return index < items.Count ? new PropertyDescriptor(_dom.Wrap(items[(int)index]), PropertyFlags.Enumerable) : null;
            }
            PropertyDescriptor own = base.GetOwnProperty(key);
            if (own != null || _className != "HTMLCollection" || key.Length == 0 || JsSymbol.IsSymbolKey(key)) return own;

            // HTMLCollection also finds elements by id or name (form.elements.username)
            if (Prototype != null && Prototype.HasProperty(key)) return null;
            foreach (DomNode item in Items)
            {
                if (item.GetAttribute("id") == key || item.GetAttribute("name") == key)
                {
                    return new PropertyDescriptor(_dom.Wrap(item), PropertyFlags.None);
                }
            }
            return null;
        }

        public override JsValue GetIndex(uint index)
        {
            List<DomNode> items = Items;
            if (index < items.Count) return _dom.Wrap(items[(int)index]);
            return base.GetIndex(index);
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (TypeConverter.TryGetArrayIndex(key, out _)) return false;
            return base.DefineOwnProperty(key, descriptor);
        }

        public override bool Set(string key, JsValue value, JsValue receiver)
        {
            if (TypeConverter.TryGetArrayIndex(key, out _)) return false;
            return base.Set(key, value, receiver);
        }

        public override IEnumerable<string> OwnKeys()
        {
            int count = Items.Count;
            var keys = new List<string>(count + 4);
            for (int i = 0; i < count; i++) keys.Add(TypeConverter.IndexToString((uint)i));
            keys.AddRange(base.OwnKeys());
            return keys;
        }

        public override string InspectOverride => $"{_className}({Items.Count})";
    }

    // element.dataset: data-* attributes as camelCase properties (data-user-id <-> dataset.userId)
    internal sealed class DomStringMap : JsObject
    {
        private readonly PageDom _dom;
        private readonly DomNode _element;

        public DomStringMap(JsObject prototype, PageDom dom, DomNode element) : base(prototype)
        {
            _dom = dom;
            _element = element;
        }

        public override string ClassName => "DOMStringMap";

        private static string ToAttribute(string key)
        {
            var sb = new StringBuilder("data-");
            foreach (char c in key)
            {
                if (c >= 'A' && c <= 'Z') sb.Append('-').Append(char.ToLowerInvariant(c));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string ToKey(string attribute)
        {
            var sb = new StringBuilder();
            string rest = attribute.Substring(5);
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == '-' && i + 1 < rest.Length && rest[i + 1] >= 'a' && rest[i + 1] <= 'z')
                {
                    sb.Append(char.ToUpperInvariant(rest[i + 1]));
                    i++;
                }
                else
                {
                    sb.Append(rest[i]);
                }
            }
            return sb.ToString();
        }

        private static bool IsDataKey(string key) => key.Length > 0 && !JsSymbol.IsSymbolKey(key);

        public override PropertyDescriptor GetOwnProperty(string key)
        {
            if (IsDataKey(key) && _element.Attributes.TryGetValue(ToAttribute(key), out string value))
            {
                return new PropertyDescriptor(value, PropertyFlags.All);
            }
            return base.GetOwnProperty(key);
        }

        public override JsValue Get(string key, JsValue receiver)
        {
            if (IsDataKey(key) && _element.Attributes.TryGetValue(ToAttribute(key), out string value)) return value;
            return base.Get(key, receiver);
        }

        public override bool Set(string key, JsValue value, JsValue receiver)
        {
            if (!IsDataKey(key)) return base.Set(key, value, receiver);
            _dom.SetAttribute(_element, ToAttribute(key), _dom.ToStr(value));
            return true;
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (!IsDataKey(key) || descriptor.IsAccessor) return base.DefineOwnProperty(key, descriptor);
            _dom.SetAttribute(_element, ToAttribute(key), _dom.ToStr(descriptor.Value));
            return true;
        }

        public override bool Delete(string key)
        {
            if (!IsDataKey(key)) return base.Delete(key);
            _dom.RemoveAttribute(_element, ToAttribute(key));
            return true;
        }

        public override IEnumerable<string> OwnKeys()
        {
            var keys = _element.Attributes.Keys
                .Where(name => name.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
                .Select(name => ToKey(name.ToLowerInvariant()))
                .ToList();
            keys.AddRange(base.OwnKeys());
            return keys;
        }
    }
}
