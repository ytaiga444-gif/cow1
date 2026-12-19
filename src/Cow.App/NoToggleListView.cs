namespace Cow.App;

/// <summary>
/// チェックボックス付き ListView。標準ではダブルクリックでチェックが反転してしまうため、
/// チェックボックス以外の場所でのダブルクリックは「行の選択 + DoubleClick イベント」だけにする。
/// チェックボックスの上でのダブルクリックは標準どおり（反転する）。
/// </summary>
public sealed class NoToggleListView : ListView
{
    private const int WM_LBUTTONDBLCLK = 0x0203;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_LBUTTONDBLCLK && CheckBoxes)
        {
            long lp = m.LParam.ToInt64();
            var pt = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
            var hit = HitTest(pt);
            if (hit.Item is not null && hit.Location != ListViewHitTestLocations.StateImage)
            {
                if (!hit.Item.Selected)
                {
                    SelectedItems.Clear();
                    hit.Item.Selected = true;
                }
                hit.Item.Focused = true;
                OnDoubleClick(EventArgs.Empty);
                OnMouseDoubleClick(new MouseEventArgs(MouseButtons.Left, 2, pt.X, pt.Y, 0));
                return; // 標準処理（チェックの反転）をさせない
            }
        }
        base.WndProc(ref m);
    }
}
