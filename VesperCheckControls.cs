namespace VESPER;

internal sealed class VesperCheckBox : CheckBox
{
    private readonly VesperPalette _palette;

    public VesperCheckBox(VesperPalette palette)
    {
        _palette = palette;
        FlatStyle = FlatStyle.Flat;
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_palette.HighContrast) { base.OnPaint(e); return; }

        VesperPanel.PaintBackdrop(this, e);
        int size = UiKit.Scale(this, 14);
        var mark = new Rectangle(1, (Height - size) / 2, size, size);
        VesperDrawing.CheckBox(e.Graphics, mark, _palette, CheckState == CheckState.Checked, Enabled);
        if (CheckState == CheckState.Indeterminate)
        {
            int inset = UiKit.Scale(this, 4);
            using var pen = new Pen(Enabled ? _palette.Text : _palette.Muted, Math.Max(1, UiKit.Scale(this, 2)));
            e.Graphics.DrawLine(pen, mark.Left + inset, mark.Top + mark.Height / 2, mark.Right - inset, mark.Top + mark.Height / 2);
        }
        int left = mark.Right + UiKit.Scale(this, 7);
        var caption = new Rectangle(left, 0, Math.Max(1, Width - left), Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, caption, Enabled ? _palette.Text : _palette.Muted,
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | VesperDrawing.PaintTextFlags);
        if (Focused && ShowFocusCues)
            VesperDrawing.FocusOutline(e.Graphics, Rectangle.Inflate(ClientRectangle, -1, -1), _palette.Text);
    }
}

internal sealed class VesperCheckedList(VesperPalette palette, bool collectionRows = false) : CheckedListBox
{
    internal Func<int, (Image? Thumbnail, string Title, string Detail)>? CollectionRow;

    public override int ItemHeight
    {
        get => collectionRows ? UiKit.Scale(this, 43) : base.ItemHeight;
        set => base.ItemHeight = value;
    }
    protected override CreateParams CreateParams
    {
        get
        {
            SetStyle(ControlStyles.ApplyThemingImplicitly, true);
            return base.CreateParams;
        }
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (palette.HighContrast || e.Index < 0 || e.Index >= Items.Count)
        {
            base.OnDrawItem(e);
            return;
        }

        Color background = (e.State & DrawItemState.Selected) != 0 ? palette.Selection : palette.Surface;
        using (var brush = new SolidBrush(background)) e.Graphics.FillRectangle(brush, e.Bounds);
        int size = Math.Min(UiKit.Scale(this, 13), Math.Max(1, e.Bounds.Height - 4));
        var mark = new Rectangle(e.Bounds.Left + UiKit.Scale(this, 5), e.Bounds.Top + (e.Bounds.Height - size) / 2, size, size);
        VesperDrawing.CheckBox(e.Graphics, mark, palette, GetItemChecked(e.Index), Enabled);
        int left = mark.Right + UiKit.Scale(this, 8);
        var caption = new Rectangle(left, e.Bounds.Top, Math.Max(1, e.Bounds.Right - left), e.Bounds.Height);
        if (collectionRows && CollectionRow is not null)
        {
            var (thumbnail, title, detail) = CollectionRow(e.Index);
            int thumbWidth = UiKit.Scale(this, 54), thumbHeight = UiKit.Scale(this, 32);
            var thumb = new Rectangle(left, e.Bounds.Top + (e.Bounds.Height - thumbHeight) / 2, thumbWidth, thumbHeight);
            using (var brush = new SolidBrush(palette.Selection)) e.Graphics.FillRectangle(brush, thumb);
            if (thumbnail is not null)
            {
                float scale = Math.Min((float)thumb.Width / thumbnail.Width, (float)thumb.Height / thumbnail.Height);
                int w = Math.Max(1, (int)(thumbnail.Width * scale)), h = Math.Max(1, (int)(thumbnail.Height * scale));
                e.Graphics.DrawImage(thumbnail, new Rectangle(thumb.X + (thumb.Width - w) / 2, thumb.Y + (thumb.Height - h) / 2, w, h));
            }
            else
            {
                using var ink = new SolidBrush(palette.Muted);
                int cx = thumb.X + thumb.Width / 2, cy = thumb.Y + thumb.Height / 2, d = UiKit.Scale(this, 5);
                e.Graphics.FillPolygon(ink, new Point[] { new(cx-d,cy-d), new(cx-d,cy+d), new(cx+d,cy) });
            }
            int textX = thumb.Right + UiKit.Scale(this, 9), textWidth = Math.Max(1, e.Bounds.Right - textX - UiKit.Scale(this, 4));
            var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | VesperDrawing.PaintTextFlags;
            int half = e.Bounds.Height / 2;
            TextRenderer.DrawText(e.Graphics, title, Font,
                new Rectangle(textX, e.Bounds.Top + 2, textWidth, half), Enabled ? palette.Text : palette.Muted, flags);
            TextRenderer.DrawText(e.Graphics, detail, Font,
                new Rectangle(textX, e.Bounds.Top + half, textWidth, half - 2), palette.Muted, flags);
            using var line = new Pen(Color.FromArgb(70, palette.Muted));
            e.Graphics.DrawLine(line, e.Bounds.Left + UiKit.Scale(this, 5), e.Bounds.Bottom - 1, e.Bounds.Right - UiKit.Scale(this, 5), e.Bounds.Bottom - 1);
        }
        else TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, caption, Enabled ? palette.Text : palette.Muted,
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | VesperDrawing.PaintTextFlags);
        if ((e.State & (DrawItemState.Focus | DrawItemState.NoFocusRect)) == DrawItemState.Focus)
            VesperDrawing.FocusOutline(e.Graphics, Rectangle.Inflate(e.Bounds, -1, -1), palette.Text);
    }
}
