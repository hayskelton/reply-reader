using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Text;
using System.Windows.Forms;

internal sealed class ClaudeFixtureWindow : NativeWindow, IDisposable
{
    private const int GetObject = 0x003D;
    private const int CloseWindow = 0x0010;
    private readonly ClaudeFixtureNode root;
    private readonly Thread providerThread;
    private readonly ManualResetEventSlim ready = new ManualResetEventSlim();
    private Exception error;

    internal ClaudeFixtureWindow(ClaudeFixtureNode root)
    {
        this.root = root;
        providerThread = new Thread(Run) { IsBackground = true, Name = "Claude lookup fixture" };
        providerThread.SetApartmentState(ApartmentState.STA);
        providerThread.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("The UI Automation fixture did not start.");
        if (error != null) throw new InvalidOperationException("The UI Automation fixture could not start.", error);
    }

    private void Run()
    {
        try
        {
            CreateHandle(new CreateParams { Caption = "Reply Reader synthetic UI Automation fixture" });
            root.Window = Handle;
            ready.Set();
            System.Windows.Forms.Application.Run();
        }
        catch (Exception failure)
        {
            error = failure;
            ready.Set();
        }
        finally { if (Handle != IntPtr.Zero) DestroyHandle(); }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == GetObject && message.LParam.ToInt64() == AutomationInteropProvider.RootObjectId)
        {
            message.Result = AutomationInteropProvider.ReturnRawElementProvider(Handle, message.WParam, message.LParam, root);
            return;
        }
        if (message.Msg == CloseWindow)
        {
            System.Windows.Forms.Application.ExitThread();
            return;
        }
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) PostMessage(Handle, CloseWindow, IntPtr.Zero, IntPtr.Zero);
        if (!providerThread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("The UI Automation fixture did not exit.");
        ready.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}

// The fixture provides the Windows UI Automation properties and text ranges used by
// the reader. Every node and every character in it is synthetic.
[ComVisible(true)]
public sealed class ClaudeFixtureNode : IRawElementProviderFragmentRoot, ITextProvider, ISelectionItemProvider
{
    private static int nextId;
    private readonly int id = Interlocked.Increment(ref nextId);
    private readonly ControlType type;
    private readonly string name;
    private readonly List<ClaudeFixtureNode> children = new List<ClaudeFixtureNode>();
    private ClaudeFixtureNode parent;
    private string documentText;
    private int start, end;
    private List<Tuple<int,int>> hiddenText;

    internal string LocalRole;
    internal string ClassName = "";
    internal string AutomationId = "";
    internal string Content = "";
    internal bool Offscreen;
    internal bool Enabled = true;
    internal bool Selected;
    internal bool ReturnsParentRange;
    internal bool HiddenText;
    internal bool SelectedText;
    internal bool Password;
    internal bool Inline;
    internal IntPtr Window;

    internal ClaudeFixtureNode(ControlType type, string name = "")
    {
        this.type = type;
        this.name = name;
    }

    internal ClaudeFixtureNode Add(params ClaudeFixtureNode[] nodes)
    {
        foreach (var node in nodes)
        {
            node.parent = this;
            children.Add(node);
        }
        return this;
    }

    internal void IndexText()
    {
        var text = new StringBuilder();
        IndexText(text, new List<Tuple<int,int>>());
        documentText = text.ToString();
    }

    private void IndexText(StringBuilder text, List<Tuple<int,int>> hidden)
    {
        hiddenText = hidden;
        start = text.Length;
        if (Content.Length != 0)
        {
            text.Append(Content);
            if (!Inline) text.Append('\n');
        }
        foreach (var child in children) child.IndexText(text, hidden);
        end = text.Length;
        if (HiddenText) hidden.Add(Tuple.Create(start, end));
    }

    internal Tuple<int,int> FirstHidden(int from, int to)
    {
        foreach (var span in hiddenText)
            if (span.Item1 < to && span.Item2 > from)
                return Tuple.Create(Math.Max(from, span.Item1), Math.Min(to, span.Item2));
        return null;
    }

    internal ClaudeFixtureNode EnclosingNode(int rangeStart, int rangeEnd)
    {
        var enclosing = this;
        while (enclosing.parent != null && (rangeStart < enclosing.start || rangeEnd > enclosing.end))
            enclosing = enclosing.parent;
        return enclosing;
    }

    public ProviderOptions ProviderOptions { get { return ProviderOptions.ServerSideProvider; } }
    public IRawElementProviderSimple HostRawElementProvider
    {
        get { return Window == IntPtr.Zero ? null : AutomationInteropProvider.HostProviderFromHandle(Window); }
    }

    public object GetPropertyValue(int propertyId)
    {
        if (propertyId == AutomationElement.ControlTypeProperty.Id) return type.Id;
        if (propertyId == AutomationElement.NameProperty.Id) return name;
        if (propertyId == AutomationElement.LocalizedControlTypeProperty.Id) return LocalRole ?? type.LocalizedControlType;
        if (propertyId == AutomationElement.ClassNameProperty.Id) return ClassName;
        if (propertyId == AutomationElement.AutomationIdProperty.Id) return AutomationId;
        if (propertyId == AutomationElement.IsOffscreenProperty.Id) return Offscreen;
        if (propertyId == AutomationElement.IsPasswordProperty.Id) return Password;
        if (propertyId == AutomationElement.IsEnabledProperty.Id) return Enabled;
        if (propertyId == AutomationElement.IsControlElementProperty.Id ||
            propertyId == AutomationElement.IsContentElementProperty.Id) return true;
        return null;
    }

    public object GetPatternProvider(int patternId)
    {
        if ((type == ControlType.Document || SelectedText) && patternId == TextPattern.Pattern.Id) return this;
        if (type == ControlType.RadioButton && patternId == SelectionItemPattern.Pattern.Id) return this;
        return null;
    }

    public Rect BoundingRectangle { get { return Offscreen ? Rect.Empty : new Rect(0, 0, 1920, 200); } }
    public IRawElementProviderFragmentRoot FragmentRoot
    {
        get { return parent == null ? this : parent.FragmentRoot; }
    }

    public IRawElementProviderFragment Navigate(NavigateDirection direction)
    {
        switch (direction)
        {
            case NavigateDirection.Parent: return parent;
            case NavigateDirection.FirstChild: return children.Count == 0 ? null : children[0];
            case NavigateDirection.LastChild: return children.Count == 0 ? null : children[children.Count - 1];
            case NavigateDirection.NextSibling: return Sibling(1);
            case NavigateDirection.PreviousSibling: return Sibling(-1);
            default: return null;
        }
    }

    private ClaudeFixtureNode Sibling(int offset)
    {
        if (parent == null) return null;
        int index = parent.children.IndexOf(this) + offset;
        return index < 0 || index >= parent.children.Count ? null : parent.children[index];
    }

    public int[] GetRuntimeId()
    {
        return parent == null ? null : new[] { AutomationInteropProvider.AppendRuntimeId, id };
    }

    public IRawElementProviderSimple[] GetEmbeddedFragmentRoots() { return null; }
    public IRawElementProviderFragment ElementProviderFromPoint(double x, double y) { return null; }
    public IRawElementProviderFragment GetFocus() { return null; }
    public void SetFocus() { throw new NotSupportedException(); }

    public bool IsSelected { get { return Selected; } }
    public IRawElementProviderSimple SelectionContainer { get { return parent; } }
    public void AddToSelection() { throw new NotSupportedException(); }
    public void RemoveFromSelection() { throw new NotSupportedException(); }
    public void Select() { throw new NotSupportedException(); }

    public ITextRangeProvider DocumentRange { get { return RangeFromChild(this); } }
    public SupportedTextSelection SupportedTextSelection { get { return SupportedTextSelection.Single; } }
    public ITextRangeProvider RangeFromChild(IRawElementProviderSimple child)
    {
        var node = (ClaudeFixtureNode)child;
        if (node.ReturnsParentRange) node = node.parent;
        var document = this;
        while (document.documentText == null && document.parent != null) document = document.parent;
        return new ClaudeFixtureRange(node, document.documentText, node.start, node.end);
    }
    private ClaudeFixtureNode SelectedCell()
    {
        if (SelectedText) return this;
        foreach (var child in children)
        {
            var selected = child.SelectedCell();
            if (selected != null) return selected;
        }
        return null;
    }
    public ITextRangeProvider[] GetSelection()
    {
        var selected = SelectedCell();
        return selected == null ? new ITextRangeProvider[0] : new[] { RangeFromChild(selected) };
    }
    public ITextRangeProvider[] GetVisibleRanges() { return new[] { DocumentRange }; }
    public ITextRangeProvider RangeFromPoint(Point point) { throw new NotSupportedException(); }
}

[ComVisible(true)]
public sealed class ClaudeFixtureRange : ITextRangeProvider
{
    private readonly ClaudeFixtureNode node;
    private readonly string text;
    private int start, end;

    internal ClaudeFixtureRange(ClaudeFixtureNode node, string text, int start, int end)
    {
        this.node = node;
        this.text = text;
        this.start = start;
        this.end = end;
    }

    private int Offset(TextPatternRangeEndpoint endpoint) { return endpoint == TextPatternRangeEndpoint.Start ? start : end; }
    public ITextRangeProvider Clone() { return new ClaudeFixtureRange(node, text, start, end); }
    public bool Compare(ITextRangeProvider range)
    {
        var other = (ClaudeFixtureRange)range;
        return start == other.start && end == other.end;
    }
    public int CompareEndpoints(TextPatternRangeEndpoint endpoint, ITextRangeProvider range, TextPatternRangeEndpoint target)
    {
        return Offset(endpoint).CompareTo(((ClaudeFixtureRange)range).Offset(target));
    }
    public void MoveEndpointByRange(TextPatternRangeEndpoint endpoint, ITextRangeProvider range, TextPatternRangeEndpoint target)
    {
        int offset = ((ClaudeFixtureRange)range).Offset(target);
        if (endpoint == TextPatternRangeEndpoint.Start) { start = offset; end = Math.Max(end, start); }
        else { end = offset; start = Math.Min(start, end); }
    }
    public string GetText(int maxLength)
    {
        int length = end - start;
        return text.Substring(start, maxLength < 0 ? length : Math.Min(length, maxLength));
    }
    public IRawElementProviderSimple GetEnclosingElement() { return node.EnclosingNode(start, end); }
    public IRawElementProviderSimple[] GetChildren() { return new IRawElementProviderSimple[0]; }
    public double[] GetBoundingRectangles()
    {
        if (end <= start) return new double[0];
        return new double[] { start * 2, 20, (end - start) * 2, 18 };
    }
    public object GetAttributeValue(int attributeId)
    {
        if (attributeId != TextPattern.IsHiddenAttribute.Id) return AutomationElement.NotSupported;
        var span = node.FirstHidden(start, end);
        if (span == null) return false;
        return span.Item1 == start && span.Item2 == end ? (object)true : TextPattern.MixedAttributeValue;
    }
    public ITextRangeProvider FindAttribute(int attributeId, object value, bool backward)
    {
        if (attributeId != TextPattern.IsHiddenAttribute.Id || !Equals(value, true) || backward) return null;
        var span = node.FirstHidden(start, end);
        return span == null ? null : new ClaudeFixtureRange(node, text, span.Item1, span.Item2);
    }
    public ITextRangeProvider FindText(string value, bool backward, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string part = GetText(-1);
        int at = backward ? part.LastIndexOf(value, comparison) : part.IndexOf(value, comparison);
        return at < 0 ? null : new ClaudeFixtureRange(node, text, start + at, start + at + value.Length);
    }
    public void ExpandToEnclosingUnit(TextUnit unit) { throw new NotSupportedException(); }
    public int Move(TextUnit unit, int count) { throw new NotSupportedException(); }
    public int MoveEndpointByUnit(TextPatternRangeEndpoint endpoint, TextUnit unit, int count)
    {
        if (unit != TextUnit.Character) throw new NotSupportedException();
        int old = Offset(endpoint);
        int at = Math.Max(0, Math.Min(text.Length, old + count));
        if (endpoint == TextPatternRangeEndpoint.Start) { start = at; end = Math.Max(end, start); }
        else { end = at; start = Math.Min(start, end); }
        return at - old;
    }
    public void Select() { throw new NotSupportedException(); }
    public void AddToSelection() { throw new NotSupportedException(); }
    public void RemoveFromSelection() { throw new NotSupportedException(); }
    public void ScrollIntoView(bool alignToTop) { throw new NotSupportedException(); }
}
