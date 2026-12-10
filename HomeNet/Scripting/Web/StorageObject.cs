using System.Collections.Generic;
using HomeScript.Runtime;

namespace HomeNet.Scripting.Web
{
    // localStorage / sessionStorage: besides getItem/setItem, stored keys read and write like properties
    // (localStorage.token, localStorage['x'] = 1, Object.keys(localStorage), delete localStorage.x).
    // Names the Storage prototype already has (getItem, length, ...) stay methods, as in browsers.
    internal sealed class StorageObject : JsObject
    {
        private readonly WebApi _web;

        public StorageObject(WebApi web, StorageArea area, string kind) : base(null)
        {
            _web = web;
            Area = area;
            Kind = kind;
        }

        public StorageArea Area { get; }
        public string Kind { get; }   // "localStorage" or "sessionStorage"

        public override string ClassName => "Storage";

        private static bool IsItemKey(string key) => !JsSymbol.IsSymbolKey(key);

        // A stored key is visible as a property unless the object or its prototype chain has that name
        private bool Shadowed(string key)
        {
            if (base.GetOwnProperty(key) != null) return true;
            for (JsObject? proto = Prototype; proto != null; proto = proto.Prototype)
            {
                if (proto.GetOwnProperty(key) != null) return true;
            }
            return false;
        }

        public override PropertyDescriptor? GetOwnProperty(string key)
        {
            if (IsItemKey(key) && !Shadowed(key))
            {
                string? value = Area.GetItem(key);
                if (value != null) return new PropertyDescriptor(value, PropertyFlags.All);
            }
            return base.GetOwnProperty(key);
        }

        public override JsValue Get(string key, JsValue receiver)
        {
            if (IsItemKey(key) && !Shadowed(key))
            {
                string? value = Area.GetItem(key);
                if (value != null) return value;
            }
            return base.Get(key, receiver);
        }

        public override bool Set(string key, JsValue value, JsValue receiver)
        {
            if (!IsItemKey(key) || Shadowed(key)) return base.Set(key, value, receiver);
            _web.StorageSet(this, key, value);
            return true;
        }

        public override bool DefineOwnProperty(string key, PropertyDescriptor descriptor)
        {
            if (!IsItemKey(key) || descriptor.IsAccessor || base.GetOwnProperty(key) != null) return base.DefineOwnProperty(key, descriptor);
            _web.StorageSet(this, key, descriptor.Value);
            return true;
        }

        public override bool Delete(string key)
        {
            if (IsItemKey(key) && base.GetOwnProperty(key) == null && Area.Contains(key))
            {
                _web.StorageRemove(this, key);
                return true;
            }
            return base.Delete(key);
        }

        public override IEnumerable<string> OwnKeys()
        {
            var keys = Area.Keys();
            keys.AddRange(base.OwnKeys());
            return keys;
        }
    }
}
