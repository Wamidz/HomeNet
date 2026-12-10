using System;

namespace HomeNet.Parsing
{
    [Flags]
    public enum DomKeyModifiers
    {
        None = 0,
        Shift = 1,
        Control = 2,
        Alt = 4,
        Meta = 8
    }

    // Where the renderer sends what the user does to a page that runs scripts. Every node passed in is a node of the
    // rendered snapshot (the implementation maps it to its live node with DomNode.ScriptNode). Calls arrive on the
    // UI thread; the implementation queues the matching DOM events for the page's script thread.
    //
    // With a sink, links, buttons and forms don't act by themselves: the page's script sees the click first, and
    // the browser's default action (follow the link, submit the form) runs only if no listener cancels it.
    public interface IDomEventSink
    {
        // A click on rendered content: text, a link, a button, an image.
        void Click(DomNode node);

        // A checkbox or radio button the user just switched to isChecked.
        void Toggle(DomNode node, bool isChecked);

        // The text of a text box changed while the user typed (input event).
        void Input(DomNode node, string value);

        // A value was committed: a select changed, or a text box lost focus after an edit (change event).
        void Change(DomNode node, string value);

        // keydown / keyup on a form control.
        void Key(DomNode node, string type, string key, string code, int keyCode, DomKeyModifiers modifiers);

        // A form control got or lost keyboard focus.
        void Focus(DomNode node, bool focused);
    }

    // Lets the renderer reach a sink that is attached after the page was first drawn (scripts start once the page
    // is on screen). Handlers read Sink when the user acts, not when the content was built.
    public sealed class DomEventRoute
    {
        public IDomEventSink Sink { get; set; }
    }
}
