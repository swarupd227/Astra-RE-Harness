// VB6 compatibility runtime — reviewed platform code, shipped in every faithful VB6 package.
//
// A converted form keeps VB6's shape: `txtName.Text = "x"`, `cboYear.AddItem "2024"`, `grd.TextMatrix(r, c)`.
// Each control on a form becomes one of these state objects (a field named exactly like the VB6 control); the
// .razor markup binds to them, and the converted event handlers read and write them as the VB6 code did. VB6's
// parenthesised indexed properties (`List(i)`, `TextMatrix(r, c)`, `ItemData(i)`, `Selected(i)`) become C#
// indexers: `cbo.List[i]`, `grd.TextMatrix[r, c]`. Nothing here draws anything; layout lives in the markup.
namespace Faithful.Vb6;

/// <summary>An indexed property with one index: VB6 <c>cbo.List(i)</c> → C# <c>cbo.List[i]</c>.</summary>
public sealed class Indexed<T>(Func<int, T> get, Action<int, T> set)
{
    public T this[int i] { get => get(i); set => set(i, value); }
}

/// <summary>An indexed property with two indexes: VB6 <c>grd.TextMatrix(r, c)</c> → C# <c>grd.TextMatrix[r, c]</c>.</summary>
public sealed class Indexed2<T>(Func<int, int, T> get, Action<int, int, T> set)
{
    public T this[int a, int b] { get => get(a, b); set => set(a, b, value); }
}

/// <summary>What every VB6 control has. Positions and sizes are kept in twips, as VB6 stored them.</summary>
public class VbControl
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Visible { get; set; } = true;
    public string Tag { get; set; } = "";
    public string ToolTipText { get; set; } = "";
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int TabIndex { get; set; }
    public int ForeColor { get; set; }
    public int BackColor { get; set; }
    public int Index { get; set; } = -1;
    public bool TabStop { get; set; } = true;
    public int Appearance { get; set; } = 1;
    public int BorderStyle { get; set; }
    public int MousePointer { get; set; }
    public int DragMode { get; set; }
    public int HelpContextID { get; set; }
    public int WhatsThisHelpID { get; set; }
    public bool CausesValidation { get; set; } = true;
    public string FontName { get; set; } = "MS Sans Serif";
    public float FontSize { get; set; } = 8.25f;
    public bool FontBold { get; set; }
    public bool FontItalic { get; set; }
    public bool FontUnderline { get; set; }
    public bool FontStrikethru { get; set; }
    /// <summary>VB6 <c>ctl.Font.Name</c> / <c>ctl.Font.Size</c> … — the same values as the Font* properties.</summary>
    public VbFont Font => new(this);
    public object? Container { get; set; }
    public object? Parent { get; set; }
    /// <summary>The UI asks for focus here; the markup moves it. A no-op outside a page.</summary>
    public bool FocusRequested { get; private set; }
    public void SetFocus() => FocusRequested = true;
    public void Refresh() { }
    public void ZOrder(int position = 0) { }
    public void Move(int left, int top = -1, int width = -1, int height = -1)
    {
        Left = left;
        if (top >= 0) Top = top;
        if (width >= 0) Width = width;
        if (height >= 0) Height = height;
    }
}

/// <summary>A control's font as VB6 code addresses it (<c>lbl.Font.Bold = True</c>).</summary>
public sealed class VbFont(VbControl owner)
{
    public string Name { get => owner.FontName; set => owner.FontName = value; }
    public float Size { get => owner.FontSize; set => owner.FontSize = value; }
    public bool Bold { get => owner.FontBold; set => owner.FontBold = value; }
    public bool Italic { get => owner.FontItalic; set => owner.FontItalic = value; }
    public bool Underline { get => owner.FontUnderline; set => owner.FontUnderline = value; }
    public bool Strikethrough { get => owner.FontStrikethru; set => owner.FontStrikethru = value; }
}

/// <summary>
/// A third-party ActiveX control the runtime has no specific type for (a spin box, a custom label, a date picker …):
/// the properties VB6 code commonly sets on such controls, plus a bag for anything else
/// (<c>ctl["SpecialProperty"] = x</c>). Name the ProgID in a comment where it is declared.
/// </summary>
public class VbActiveXControl : VbControl
{
    private readonly Dictionary<string, object?> _bag = new(StringComparer.OrdinalIgnoreCase);
    public string Caption { get; set; } = "";
    public string Text { get; set; } = "";
    public object? Value { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public bool Locked { get; set; }
    public int ListIndex { get; set; } = -1;
    public object? this[string property] { get => _bag.GetValueOrDefault(property); set => _bag[property] = value; }

    // MSComctlLib.Toolbar — the ActiveX control VB6 apps use most: tlb.Buttons(1).Enabled, tlb.Buttons.Add ..., tlb.ImageList.
    public VbToolbarButtons Buttons { get; } = new();
    public object? ImageList { get; set; }
    public bool AllowCustomize { get; set; } = true;

    // VSPrinter / printer-dialog ActiveX: the selected device (printer name) and the installed devices.
    public string Device { get; set; } = "";
    public List<string> Devices { get; } = [];
    public int DeviceCount => Devices.Count;
}

/// <summary>One button of a VB6 Toolbar (<c>MSComctlLib.Button</c>).</summary>
public class VbToolbarButton
{
    public string Key { get; set; } = "";
    public string Caption { get; set; } = "";
    public string ToolTipText { get; set; } = "";
    public string Description { get; set; } = "";
    public object? Image { get; set; }
    public object? Tag { get; set; }
    public int Style { get; set; }
    public int Value { get; set; }
    public int Index { get; internal set; }
    public bool Enabled { get; set; } = true;
    public bool Visible { get; set; } = true;
}

/// <summary>A Toolbar's <c>Buttons</c> collection: 1-based like VB6, also by key; <c>Add(index, key, caption, style, image)</c>.</summary>
public class VbToolbarButtons : IEnumerable<VbToolbarButton>
{
    private readonly List<VbToolbarButton> _items = [];
    public int Count => _items.Count;
    public VbToolbarButton this[int index] => _items[index - 1];
    public VbToolbarButton this[string key] => _items.First(b => string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase));
    public VbToolbarButton this[object indexOrKey] => indexOrKey is string s ? this[s] : this[Convert.ToInt32(indexOrKey)];

    public VbToolbarButton Add(object? index = null, object? key = null, object? caption = null, object? style = null, object? image = null)
    {
        var b = new VbToolbarButton
        {
            Key = key?.ToString() ?? "", Caption = caption?.ToString() ?? "", Image = image,
            Style = style is null ? 0 : Convert.ToInt32(style),
        };
        var at = index is null ? _items.Count : Math.Clamp(Convert.ToInt32(index) - 1, 0, _items.Count);
        _items.Insert(at, b);
        for (var i = 0; i < _items.Count; i++) _items[i].Index = i + 1;
        return b;
    }

    public void Remove(object indexOrKey) { _items.Remove(this[indexOrKey]); for (var i = 0; i < _items.Count; i++) _items[i].Index = i + 1; }
    public void Clear() => _items.Clear();
    public IEnumerator<VbToolbarButton> GetEnumerator() => _items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>VB6 CommonDialog (comdlg32.ocx): the dialogs are answered by the host; the properties keep their VB6 names.</summary>
public class VbCommonDialog : VbControl
{
    public string FileName { get; set; } = "";
    public string FileTitle { get; set; } = "";
    public string Filter { get; set; } = "";
    public int FilterIndex { get; set; }
    public string InitDir { get; set; } = "";
    public string DialogTitle { get; set; } = "";
    public string DefaultExt { get; set; } = "";
    public int Flags { get; set; }
    public bool CancelError { get; set; }
    public int Color { get; set; }
    public int Copies { get; set; } = 1;
    public void ShowOpen() { }
    public void ShowSave() { }
    public void ShowPrinter() { }
    public void ShowColor() { }
    public void ShowFont() { }
}

public class VbLabel : VbControl
{
    public string Caption { get; set; } = "";
    public int Alignment { get; set; }
}

public class VbTextBox : VbControl
{
    public string Text { get; set; } = "";
    public bool Locked { get; set; }
    public int MaxLength { get; set; }
    public int SelStart { get; set; }
    public int SelLength { get; set; }
    public string SelText { get; set; } = "";
}

public class VbCommandButton : VbControl
{
    public string Caption { get; set; } = "";
    public bool Value { get; set; }
    public bool Default { get; set; }
    public bool Cancel { get; set; }
}

/// <summary>VB6 CheckBox: Value is 0 (unchecked), 1 (checked) or 2 (grayed).</summary>
public class VbCheckBox : VbControl
{
    public string Caption { get; set; } = "";
    public int Value { get; set; }
}

public class VbOptionButton : VbControl
{
    public string Caption { get; set; } = "";
    public bool Value { get; set; }
}

public class VbFrame : VbControl
{
    public string Caption { get; set; } = "";
}

public class VbPictureBox : VbControl
{
    public string Picture { get; set; } = "";
    public void Cls() { }
}

public class VbTimer : VbControl
{
    public int Interval { get; set; }
}

public class VbProgressBar : VbControl
{
    public double Min { get; set; }
    public double Max { get; set; } = 100;
    public double Value { get; set; }
}

/// <summary>VB6 ListBox and ComboBox: an ordered list of strings, each with an ItemData number and a Selected flag.</summary>
public class VbListBox : VbControl
{
    private readonly List<string> _items = new();
    private readonly List<int> _data = new();
    private readonly List<bool> _selected = new();

    public VbListBox()
    {
        List = new Indexed<string>(i => _items[i], (i, v) => _items[i] = v);
        ItemData = new Indexed<int>(i => _data[i], (i, v) => _data[i] = v);
        Selected = new Indexed<bool>(i => _selected[i], (i, v) => _selected[i] = v);
    }

    public Indexed<string> List { get; }
    public Indexed<int> ItemData { get; }
    public Indexed<bool> Selected { get; }
    public int ListCount => _items.Count;
    /// <summary>-1 when nothing is selected, as in VB6.</summary>
    public int ListIndex { get; set; } = -1;
    public int NewIndex { get; private set; } = -1;
    public bool Sorted { get; set; }
    public int MultiSelect { get; set; }
    public int SelCount => _selected.Count(s => s);
    public IReadOnlyList<string> Items => _items;

    /// <summary>The selected item's text (VB6 <c>Text</c>); setting it selects a matching item.</summary>
    public virtual string Text
    {
        get => ListIndex >= 0 && ListIndex < _items.Count ? _items[ListIndex] : "";
        set => ListIndex = _items.FindIndex(x => string.Equals(x, value, StringComparison.Ordinal));
    }

    public void AddItem(string item, int index = -1)
    {
        if (index < 0 || index > _items.Count)
        {
            if (Sorted)
            {
                index = _items.FindIndex(x => string.Compare(x, item, StringComparison.OrdinalIgnoreCase) > 0);
                if (index < 0) index = _items.Count;
            }
            else index = _items.Count;
        }
        _items.Insert(index, item);
        _data.Insert(index, 0);
        _selected.Insert(index, false);
        NewIndex = index;
    }

    public void RemoveItem(int index)
    {
        _items.RemoveAt(index);
        _data.RemoveAt(index);
        _selected.RemoveAt(index);
        if (ListIndex >= _items.Count) ListIndex = _items.Count - 1;
    }

    public void Clear()
    {
        _items.Clear();
        _data.Clear();
        _selected.Clear();
        ListIndex = -1;
    }
}

/// <summary>VB6 ComboBox: a list plus free text (Style 0/1) or a fixed drop-down list (Style 2).</summary>
public class VbComboBox : VbListBox
{
    private string _text = "";
    public int Style { get; set; }
    public bool Locked { get; set; }
    public int SelStart { get; set; }
    public int SelLength { get; set; }

    public override string Text
    {
        get => Style == 2 || ListIndex >= 0 ? base.Text : _text;
        set
        {
            base.Text = value;
            _text = value;
        }
    }
}

/// <summary>
/// VSFlexGrid / MSFlexGrid: a grid of strings with fixed header rows and columns. VB6 code addresses it by
/// <c>Rows</c>, <c>Cols</c>, <c>Row</c>, <c>Col</c>, <c>TextMatrix(r, c)</c> and <c>Text</c> (the current cell).
/// </summary>
public class VbFlexGrid : VbControl
{
    private readonly List<List<string>> _cells = new();
    private readonly List<int> _colWidths = new();
    private int _cols = 2;

    public VbFlexGrid()
    {
        TextMatrix = new Indexed2<string>((r, c) => _cells[r][c], (r, c, v) => _cells[r][c] = v);
        ColWidth = new Indexed<int>(c => _colWidths[c], (c, v) => _colWidths[c] = v);
        RowHeight = new Indexed<int>(_ => 240, (_, _) => { });
        ColAlignment = new Indexed<int>(_ => 0, (_, _) => { });
        Rows = 2;
    }

    public Indexed2<string> TextMatrix { get; }
    public Indexed<int> ColWidth { get; }
    public Indexed<int> RowHeight { get; }
    public Indexed<int> ColAlignment { get; }
    public int FixedRows { get; set; } = 1;
    public int FixedCols { get; set; } = 1;
    public int Row { get; set; } = 1;
    public int Col { get; set; } = 1;
    public int RowSel { get; set; }
    public int ColSel { get; set; }
    public int TopRow { get; set; }
    public bool Redraw { get; set; } = true;
    public int CellBackColor { get; set; }
    public int CellForeColor { get; set; }
    public bool CellFontBold { get; set; }

    // VSFlexGrid cell properties (Cell(flexcpX, r1, c1, r2, c2) = v) and view members: kept as state, since the page
    // draws the grid from TextMatrix; a test can read back what a routine set.
    private readonly Dictionary<(VbFlexGridProperty, int, int), object?> _cellProps = new();

    /// <summary>VSFlexGrid <c>.Cell(prop, row1, col1[, row2, col2]) = value</c>: sets the property on every cell of the range.</summary>
    public void Cell(VbFlexGridProperty property, int row1, int col1, int row2, int col2, object? value)
    {
        for (var r = Math.Min(row1, row2); r <= Math.Max(row1, row2); r++)
            for (var c = Math.Min(col1, col2); c <= Math.Max(col1, col2); c++)
                if (property == VbFlexGridProperty.flexcpText && r < Rows && c < Cols) _cells[r][c] = Convert.ToString(value) ?? "";
                else _cellProps[(property, r, c)] = value;
    }

    public void Cell(VbFlexGridProperty property, int row, int col, object? value) => Cell(property, row, col, row, col, value);

    /// <summary>VSFlexGrid <c>.Cell(prop, row, col)</c> read.</summary>
    public object? Cell(VbFlexGridProperty property, int row, int col) =>
        property == VbFlexGridProperty.flexcpText ? _cells[row][col] : _cellProps.GetValueOrDefault((property, row, col));

    public void ShowCell(int row, int col) { if (row < TopRow) TopRow = row; }
    public void EditCell() { }
    public int EditSelStart { get; set; }
    public int EditSelLength { get; set; }
    public string EditText { get; set; } = "";
    public int BottomRow => Math.Max(TopRow, Rows - 1);
    public int RowPos(int row) => row * 240;
    public int ColPos(int col) => col * 1000;
    public int ClientHeight { get; set; } = 2400;
    public int ClientWidth { get; set; } = 6000;
    public int BackColorBkg { get; set; }
    public int GridColor { get; set; }
    public int GridColorFixed { get; set; }
    public int ForeColorFixed { get; set; }
    public int SheetBorder { get; set; }
    public string WallPaper { get; set; } = "";
    public bool RowIsVisible(int row) => row >= TopRow && row <= BottomRow;
    public bool ColIsVisible(int col) => col >= 0 && col < Cols;
    public int BackColorFixed { get; set; }
    public int BackColorSel { get; set; }
    public int ForeColorSel { get; set; }

    public int Rows
    {
        get => _cells.Count;
        set
        {
            while (_cells.Count < value) _cells.Add(Enumerable.Repeat("", _cols).ToList());
            if (_cells.Count > value) _cells.RemoveRange(value, _cells.Count - value);
        }
    }

    public int Cols
    {
        get => _cols;
        set
        {
            _cols = value;
            foreach (var row in _cells)
            {
                while (row.Count < value) row.Add("");
                if (row.Count > value) row.RemoveRange(value, row.Count - value);
            }
            while (_colWidths.Count < value) _colWidths.Add(1000);
            if (_colWidths.Count > value) _colWidths.RemoveRange(value, _colWidths.Count - value);
        }
    }

    /// <summary>The current cell's text (<c>Row</c>, <c>Col</c>).</summary>
    public string Text
    {
        get => _cells[Row][Col];
        set => _cells[Row][Col] = value;
    }

    /// <summary>Adds a row; <paramref name="item"/> holds the cells separated by tabs, as in VB6.</summary>
    public void AddItem(string item, int index = -1)
    {
        var row = item.Split('\t').Take(_cols).ToList();
        while (row.Count < _cols) row.Add("");
        if (index < 0 || index > _cells.Count) _cells.Add(row);
        else _cells.Insert(index, row);
    }

    public void RemoveItem(int index) => _cells.RemoveAt(index);

    /// <summary>Empties every cell, keeping the size (VB6 <c>Clear</c>).</summary>
    public void Clear()
    {
        foreach (var row in _cells)
            for (var c = 0; c < row.Count; c++) row[c] = "";
    }

    public IReadOnlyList<IReadOnlyList<string>> Cells => _cells;
}

/// <summary>A VB6 control array (<c>txtField(3).Text</c> → <c>txtField[3].Text</c>), indexed as VB6 indexed it.</summary>
public sealed class VbControlArray<T> where T : VbControl, new()
{
    private readonly SortedDictionary<int, T> _items = new();

    public VbControlArray() { }

    /// <summary>A control array whose elements 0..count-1 exist at design time.</summary>
    public VbControlArray(int count)
    {
        for (var i = 0; i < count; i++) _ = this[i];
    }

    /// <summary>A control array built from its design-time elements (each with its Index set).</summary>
    public VbControlArray(params T[] elements)
    {
        foreach (var e in elements) _items[e.Index >= 0 ? e.Index : _items.Count] = e;
    }

    public T this[int index]
    {
        get
        {
            if (!_items.TryGetValue(index, out var c)) _items[index] = c = new T { Index = index };
            return c;
        }
        set
        {
            value.Index = index;
            _items[index] = value;
        }
    }

    public int Count => _items.Count;
    public int LBound() => _items.Count == 0 ? 0 : _items.Keys.First();
    public int UBound() => _items.Count == 0 ? -1 : _items.Keys.Last();
    /// <summary>VB6 <c>Load ctl(i)</c>: adds an element at run time.</summary>
    public void Load(int index) => _ = this[index];
    /// <summary>VB6 <c>Unload ctl(i)</c>.</summary>
    public void Unload(int index) => _items.Remove(index);
    public IEnumerable<T> Items => _items.Values;
}

/// <summary>VSFlexGrid's CellPropertySettings (the values VSFlexGrid8 uses).</summary>
public enum VbFlexGridProperty
{
    flexcpText = 0, flexcpTextStyle = 1, flexcpAlignment = 2, flexcpPicture = 3, flexcpPictureAlignment = 4,
    flexcpChecked = 5, flexcpBackColor = 6, flexcpForeColor = 7, flexcpFloodPercent = 8, flexcpFloodColor = 9,
    flexcpFont = 10, flexcpFontName = 11, flexcpFontSize = 12, flexcpFontBold = 13, flexcpFontItalic = 14,
    flexcpFontUnderline = 15, flexcpFontStrikethru = 16, flexcpFontWidth = 17,
}

/// <summary>Scripting.Dictionary members a conversion to <c>Dictionary&lt;object, object&gt;</c> keeps using.</summary>
public static class VbDictionaryExtensions
{
    public static bool Exists(this Dictionary<object, object> d, object key) => d.ContainsKey(key);
    public static object[] Keys(this Dictionary<object, object> d, int _ = 0) => d.Keys.ToArray();
    public static object[] Items(this Dictionary<object, object> d) => d.Values.ToArray();
    public static void RemoveAll(this Dictionary<object, object> d) => d.Clear();

    /// <summary><c>dict.Item(key)</c>: Scripting.Dictionary returns Empty (and adds the key) when it is missing.</summary>
    public static object? Item(this Dictionary<object, object> d, object key)
    {
        if (d.TryGetValue(key, out var v)) return v;
        d[key] = null!;
        return null;
    }

    extension(Dictionary<object, object> d)
    {
        /// <summary>
        /// Scripting.Dictionary.CompareMode. A .NET dictionary's comparer is fixed when it is created, so setting this
        /// changes nothing: a dictionary that needs text (case-insensitive) keys must be created with
        /// <c>new Dictionary&lt;object, object&gt;(VbTextKeyComparer.Instance)</c>.
        /// </summary>
        public Microsoft.VisualBasic.CompareMethod CompareMode
        {
            get => d.Comparer is VbTextKeyComparer ? Microsoft.VisualBasic.CompareMethod.Text : Microsoft.VisualBasic.CompareMethod.Binary;
            set { }
        }
    }
}

/// <summary>Scripting.Dictionary with CompareMode = vbTextCompare: string keys compare without regard to case.</summary>
public sealed class VbTextKeyComparer : IEqualityComparer<object>
{
    public static readonly VbTextKeyComparer Instance = new();
    public new bool Equals(object? x, object? y) => x is string a && y is string b
        ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase) : object.Equals(x, y);
    public int GetHashCode(object o) => o is string s ? StringComparer.OrdinalIgnoreCase.GetHashCode(s) : o.GetHashCode();
}
