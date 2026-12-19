namespace Cow.App;

/// <summary>
/// チェックボックス付き TreeView。標準ではチェックボックスをダブルクリックすると、
/// 画面のチェック表示と Checked（AfterCheck）がずれる不具合があるため、
/// チェックボックス上のダブルクリックは 1 回のクリックとして扱う。
/// </summary>
public sealed class SafeCheckTreeView : TreeView
{
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_LBUTTONDBLCLK && CheckBoxes)
        {
            long lp = m.LParam.ToInt64();
            var hit = HitTest(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            if (hit.Location == TreeViewHitTestLocations.StateImage)
                m.Msg = WM_LBUTTONDOWN;
        }
        base.WndProc(ref m);
    }
}
