// UndoTreeDetailForm.cs
// 撤销树节点详情弹窗（展示 operation_items 子项与 operation_events 事件日志）及 Vault 空间清理弹窗
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class UndoTreeDetailForm : Form
    {
        readonly UndoOpNode _node;
        DoubleBufferedListView _lvItems;
        DoubleBufferedListView _lvEvents;
        Label _lblFooter;

        public UndoTreeDetailForm(UndoOpNode node)
        {
            _node = node ?? new UndoOpNode();
            InitializeUi();
            Shown += (s, e) => LoadDetailsAsync();
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = string.Format("操作详情 #{0} — {1}", _node.Id, _node.Title ?? _node.Kind);
            Size = new Size(860, 560);
            MinimumSize = new Size(700, 440);
            StartPosition = FormStartPosition.CenterParent;

            var cardTop = new Panel
            {
                Location = new Point(12, 12),
                Size = new Size(820, 84),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            cardTop.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, cardTop.ClientRectangle, UiTheme.CardBorder, 6);

            string title = string.Format("#{0}  [{1}]  {2}",
                _node.Id,
                FormatKind(_node.Kind),
                _node.Title ?? "");
            var lblTitle = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(650, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontBold(10.5F),
                ForeColor = UiTheme.Teal,
                Text = title
            };

            var lblBadge = new Label
            {
                Location = new Point(686, 10),
                Size = new Size(118, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = UiTheme.FontBold(8.6F),
                Text = FormatState(_node.State),
                BackColor = _node.State == "applied" ? UiTheme.SuccessSoft : (_node.State == "undone" ? UiTheme.BtnNeutral : UiTheme.WarningSoft),
                ForeColor = _node.State == "applied" ? UiTheme.Success : (_node.State == "undone" ? UiTheme.TextSub : UiTheme.Warning)
            };

            string meta = string.Format("时间：{0}   父节点：{1}   指针：{2}   目标：{3}",
                FormatTime(_node.CreatedAt),
                _node.ParentId.HasValue ? ("#" + _node.ParentId.Value) : "根",
                _node.IsCurrent ? "当前位置" : "历史节点",
                _node.TargetSummary ?? "--");
            var lblMeta = new Label
            {
                Location = new Point(14, 38),
                Size = new Size(790, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.4F),
                ForeColor = UiTheme.TextSub,
                Text = meta
            };

            string stats = string.Format("子项统计：共 {0} 项 · 总体积 {1} · 引擎：{2}{3}",
                _node.ItemCount,
                FormatUtil.FormatBytes(_node.TotalBytes),
                _node.Engine ?? "FastCopyEngine",
                string.IsNullOrEmpty(_node.ErrorMessage) ? "" : ("   错误：" + _node.ErrorMessage));
            var lblStats = new Label
            {
                Location = new Point(14, 58),
                Size = new Size(790, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.2F),
                ForeColor = string.IsNullOrEmpty(_node.ErrorMessage) ? UiTheme.TextSub : UiTheme.Danger,
                Text = stats
            };

            cardTop.Controls.AddRange(new Control[] { lblTitle, lblBadge, lblMeta, lblStats });

            var tabs = new TabControl
            {
                Location = new Point(12, 104),
                Size = new Size(820, 366),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(9F)
            };

            var tabItems = new TabPage("  📁 文件子项明细  ") { BackColor = UiTheme.Bg, Padding = new Padding(4) };
            _lvItems = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvItems.Columns.Add("#", 42, HorizontalAlignment.Center);
            _lvItems.Columns.Add("动作", 68, HorizontalAlignment.Center);
            _lvItems.Columns.Add("类型", 52, HorizontalAlignment.Center);
            _lvItems.Columns.Add("状态", 78, HorizontalAlignment.Center);
            _lvItems.Columns.Add("大小", 82, HorizontalAlignment.Right);
            _lvItems.Columns.Add("源路径", 220, HorizontalAlignment.Left);
            _lvItems.Columns.Add("目标路径", 220, HorizontalAlignment.Left);
            _lvItems.Columns.Add("冲突 / Vault / 错误", 180, HorizontalAlignment.Left);
            tabItems.Controls.Add(_lvItems);

            var tabEvents = new TabPage("  📜 状态流转与审计事件  ") { BackColor = UiTheme.Bg, Padding = new Padding(4) };
            _lvEvents = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvEvents.Columns.Add("时间", 148, HorizontalAlignment.Center);
            _lvEvents.Columns.Add("事件类型", 136, HorizontalAlignment.Center);
            _lvEvents.Columns.Add("明细", 510, HorizontalAlignment.Left);
            tabEvents.Controls.Add(_lvEvents);

            tabs.TabPages.AddRange(new[] { tabItems, tabEvents });

            _lblFooter = new Label
            {
                Location = new Point(14, 480),
                Size = new Size(560, 26),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.5F),
                ForeColor = UiTheme.TextSub,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "正在加载 SQLite 子项明细..."
            };

            var btnCopy = UiTheme.CreateButton("📋 复制诊断摘要", 596, 476, 134, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnCopy.Click += OnCopySummary;

            var btnClose = UiTheme.CreateButton("关闭", 738, 476, 94, 34, UiTheme.Primary, Color.White, true);
            btnClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnClose.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { cardTop, tabs, _lblFooter, btnCopy, btnClose });
        }

        void LoadDetailsAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var items = UndoTreeStore.LoadReadOnlyItems(_node.Id);
                var events = UndoTreeStore.LoadReadOnlyEvents(_node.Id);
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((Action)(() =>
                    {
                        _lvItems.BeginUpdate();
                        _lvItems.Items.Clear();
                        foreach (var it in items)
                        {
                            var li = new ListViewItem(it.Seq.ToString());
                            li.SubItems.Add(it.Action ?? "");
                            li.SubItems.Add(it.IsDir ? "目录" : "文件");
                            li.SubItems.Add(it.State ?? "");
                            li.SubItems.Add(it.IsDir ? "--" : (it.SrcSize.HasValue ? FormatUtil.FormatBytes(it.SrcSize.Value) : "--"));
                            li.SubItems.Add(it.SrcPath ?? "");
                            li.SubItems.Add(it.DstPath ?? "");
                            string extra = "";
                            if (!string.IsNullOrEmpty(it.LastErrorMessage)) extra = it.LastErrorMessage;
                            else if (!string.IsNullOrEmpty(it.BeforeVaultState) && it.BeforeVaultState != "none") extra = "Vault前:" + it.BeforeVaultState;
                            else if (!string.IsNullOrEmpty(it.AfterVaultState) && it.AfterVaultState != "none") extra = "Vault后:" + it.AfterVaultState;
                            li.SubItems.Add(extra);

                            if (it.State == "failed" || it.State == "conflict")
                                li.ForeColor = UiTheme.Danger;
                            else if (it.State == "undone")
                                li.ForeColor = UiTheme.TextSub;

                            _lvItems.Items.Add(li);
                        }
                        _lvItems.EndUpdate();

                        _lvEvents.BeginUpdate();
                        _lvEvents.Items.Clear();
                        foreach (var ev in events)
                        {
                            var li = new ListViewItem(FormatTime(ev.Ts));
                            li.SubItems.Add(ev.Event ?? "");
                            li.SubItems.Add(ev.Detail ?? "");
                            _lvEvents.Items.Add(li);
                        }
                        _lvEvents.EndUpdate();

                        _lblFooter.Text = string.Format("共 {0} 条文件子项，{1} 条审计事件 · UUID: {2}",
                            items.Count, events.Count, _node.OpUuid ?? "--");
                    }));
                }
                catch { }
            });
        }

        void OnCopySummary(object sender, EventArgs e)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("Op #{0} ({1}) [{2}] {3}\r\n", _node.Id, _node.Kind, _node.State, _node.Title);
            sb.AppendFormat("UUID: {0} | Target: {1}\r\n", _node.OpUuid, _node.TargetSummary);
            foreach (ListViewItem li in _lvItems.Items)
            {
                sb.AppendFormat("  #{0} [{1}/{2}] {3} -> {4} ({5})\r\n",
                    li.Text, li.SubItems[1].Text, li.SubItems[3].Text, li.SubItems[5].Text, li.SubItems[6].Text, li.SubItems[7].Text);
            }
            if (UiTheme.CopyTextSafe(sb.ToString()))
                _lblFooter.Text = "✔ 已将明细摘要复制到剪贴板";
        }

        internal static string FormatKind(string k)
        {
            if (k == "copy") return "复制";
            if (k == "move") return "移动";
            if (k == "delete_to_vault") return "删至Vault";
            if (k == "restore_from_vault") return "恢复";
            return k ?? "--";
        }

        internal static string FormatState(string s)
        {
            if (s == "applied") return "✔ 已生效";
            if (s == "undone") return "↩ 已撤销";
            if (s == "partially_applied") return "⚠ 部分生效";
            if (s == "failed") return "❌ 失败";
            if (s == "crashed") return "💥 异常中断";
            if (s == "running") return "⏳ 执行中";
            if (s == "planned") return "📝 已计划";
            return s ?? "--";
        }

        internal static string FormatTime(long ms)
        {
            if (ms <= 0) return "--";
            try
            {
                var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                return dt.ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch { return "--"; }
        }
    }

    internal class VaultCleanupDialog : Form
    {
        readonly Label _lblSummary;
        readonly CheckBox _chkIncludeOverCap;
        readonly Button _btnClean, _btnClose;
        public bool Cleaned { get; private set; }

        public VaultCleanupDialog()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "🧹 Undo Tree Vault 保险箱空间清理";
            Size = new Size(490, 260);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblH = new Label
            {
                Location = new Point(18, 16),
                Size = new Size(436, 24),
                Font = UiTheme.FontBold(10.2F),
                ForeColor = UiTheme.Teal,
                Text = "清理可安全回收的历史覆盖/删除备份文件"
            };

            _lblSummary = new Label
            {
                Location = new Point(18, 48),
                Size = new Size(436, 60),
                Font = UiTheme.FontRegular(9.2F),
                ForeColor = UiTheme.TextMain,
                Text = "正在统计 Vault 占用与可清理条目..."
            };

            _chkIncludeOverCap = new CheckBox
            {
                Location = new Point(18, 118),
                Size = new Size(436, 24),
                Checked = true,
                Font = UiTheme.FontRegular(9F),
                Text = "当 Vault 超过 5 GB 配额时，按时间顺序清理最旧的历史备份"
            };
            _chkIncludeOverCap.CheckedChanged += (s, e) => RefreshPreviewAsync();

            var lblHint = new Label
            {
                Location = new Point(18, 144),
                Size = new Size(436, 20),
                Font = UiTheme.FontRegular(8.2F),
                ForeColor = UiTheme.TextSub,
                Text = "提示：仍处于「已撤销」且待重做、或活动中的备份不会被误删。"
            };

            _btnClean = UiTheme.CreateButton("🧹 立即清理可回收备份", 18, 176, 190, 36, UiTheme.Warning, Color.White, true);
            _btnClean.Enabled = false;
            _btnClean.Click += OnCleanClick;

            _btnClose = UiTheme.CreateButton("关闭", 364, 176, 90, 36, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnClose.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { lblH, _lblSummary, _chkIncludeOverCap, lblHint, _btnClean, _btnClose });
            Shown += (s, e) => RefreshPreviewAsync();
        }

        void RefreshPreviewAsync()
        {
            bool cap = _chkIncludeOverCap.Checked;
            _btnClean.Enabled = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var resp = DaemonClient.SendRequest(new DaemonCommand
                {
                    Action = "undo_tree_preview_vault",
                    IncludeOverCap = cap
                }, true);
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((Action)(() =>
                    {
                        if (resp == null || !resp.Ok)
                        {
                            _lblSummary.Text = "无法获取 Vault 统计：" + (resp != null ? resp.Message : "守护进程未响应");
                            return;
                        }
                        _lblSummary.Text = string.Format(
                            "当前 Vault 总备份：{0} 个文件，共占用 {1}\r\n本次符合清理条件：{2} 个文件，可释放 {3}",
                            resp.VaultFiles, FormatUtil.FormatBytes(resp.VaultBytes),
                            resp.EligibleFiles, FormatUtil.FormatBytes(resp.EligibleBytes));
                        _btnClean.Enabled = (resp.EligibleFiles > 0);
                    }));
                }
                catch { }
            });
        }

        void OnCleanClick(object sender, EventArgs e)
        {
            bool cap = _chkIncludeOverCap.Checked;
            _btnClean.Enabled = false;
            _btnClean.Text = "正在清理...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var resp = DaemonClient.SendRequest(new DaemonCommand
                {
                    Action = "undo_tree_cleanup_vault",
                    IncludeOverCap = cap
                }, true);
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((Action)(() =>
                    {
                        Cleaned = (resp != null && resp.Ok);
                        _btnClean.Text = "🧹 立即清理可回收备份";
                        ModernDialog.Show(this,
                            (resp != null && resp.Ok) ? "Vault 清理完成" : "清理提示",
                            resp != null ? resp.Message : "操作未返回结果",
                            (resp != null && resp.Ok) ? ModernDialogType.Success : ModernDialogType.Warning);
                        RefreshPreviewAsync();
                    }));
                }
                catch { }
            });
        }
    }
}
