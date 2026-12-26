namespace Cow.App;

/// <summary>
/// チェックボックス付き TreeView。標準ではチェックボックスをダブルクリックすると、
/// 画面のチェック表示と Checked（AfterCheck）がずれる不具合があるため、
/// チェックボックス上のダブルクリックは 1 回のクリックとして扱う。
/// ファイル一覧の表示（<see cref="SetFiles"/>）も受け持つ。
/// </summary>
public sealed class SafeCheckTreeView : TreeView
{
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    /// <summary>
    /// 相対パス（/ 区切り）の一覧からツリーを作り直す。フォルダの開閉・選択・スクロール位置は保つ。
    /// ファイルのノードは Tag に相対パスを持つ。
    /// </summary>
    public void SetFiles(IEnumerable<string> files, Func<string, bool> isChecked)
    {
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(Nodes, n =>
        {
            if (n.IsExpanded) expanded.Add(n.Name);
            if (n.Tag is null && n.Checked) checkedDirs.Add(n.Name);
        });
        string? selected = SelectedNode?.Name;
        // 先頭の行が消える場合に備え、画面に見えている行を順に控えておく
        var visible = new List<string>();
        for (var n = TopNode; n is not null && visible.Count <= VisibleCount; n = n.NextVisibleNode) visible.Add(n.Name);

        var byName = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
        // 1 件ずつ画面に足すと遅いため、画面の外で組み立ててからまとめて加える
        var root = new TreeNode();
        foreach (var f in files)
        {
            var parts = f.Split('/');
            var nodes = root.Nodes;
            for (int i = 0; i < parts.Length; i++)
            {
                bool isFile = i == parts.Length - 1;
                string key = (isFile ? "f:" : "d:") + string.Join("/", parts[..(i + 1)]);
                if (!byName.TryGetValue(key, out var node))
                {
                    byName[key] = node = nodes.Add(key, parts[i]);
                    if (isFile) node.Tag = f;
                    else
                    {
                        node.ForeColor = Color.SteelBlue;
                        node.Checked = checkedDirs.Contains(key);
                    }
                }
                nodes = node.Nodes;
            }
        }
        SyncChecks(root.Nodes, isChecked);
        var topLevel = root.Nodes.Cast<TreeNode>().ToArray();
        root.Nodes.Clear();

        BeginUpdate();
        try
        {
            Nodes.Clear();
            Nodes.AddRange(topLevel);
            foreach (var name in expanded)
                if (byName.TryGetValue(name, out var n)) n.Expand();
            if (selected is not null && byName.TryGetValue(selected, out var s)) SelectedNode = s;
        }
        finally { EndUpdate(); }

        if (visible.FirstOrDefault(byName.ContainsKey) is { } top) TopNode = byName[top];
    }

    /// <summary>ファイルのチェックを合わせる。フォルダは、チェックのないものを含むようになったら外す。</summary>
    public void SyncChecks(Func<string, bool> isChecked) => SyncChecks(Nodes, isChecked);

    private static void SyncChecks(TreeNodeCollection nodes, Func<string, bool> isChecked)
    {
        foreach (TreeNode n in nodes) Sync(n);

        bool Sync(TreeNode n)
        {
            if (n.Tag is string path) return SetCheck(n, isChecked(path));
            bool all = true;
            foreach (TreeNode c in n.Nodes) all &= Sync(c);
            return SetCheck(n, n.Checked && all) || all;
        }

        static bool SetCheck(TreeNode n, bool on)
        {
            if (n.Checked != on) n.Checked = on;
            return on;
        }
    }

    private static void Visit(TreeNodeCollection nodes, Action<TreeNode> action)
    {
        foreach (TreeNode n in nodes) { action(n); Visit(n.Nodes, action); }
    }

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
