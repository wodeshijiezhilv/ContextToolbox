// UnlockerForm.cs
// 🔓 文件/文件夹占用检测与解锁面板（基于 Windows Restart Manager，零驱动、安全可靠）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class UnlockerForm : Form
    {
        string _targetPath;
        List<LockingProcessInfo> _locks = new List<LockingProcessInfo>();

        TextBox _txtTarget;
        Label _lblBadge;
        Label _lblSummary;
        DoubleBufferedListView _listView;
        Button _btnRescan;
        Button _btnElevate;
        Button _btnKillSelected;
        Button _btnUnlockRecycle;
        Button _btnUnlockPermDel;
        Button _btnRename;
        Button _btnOpenProcDir;
        Label _lblStatus;

        public UnlockerForm(string initialPath)
        {
            _targetPath = (initialPath ?? "").Trim().Trim('"');
            InitializeUi();
            Shown += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_targetPath))
                    ScanTargetAsync();
            };
        }

        void InitializeUi()
        {
            DoubleBuffered = true;
            UiTheme.ApplyFormBase(this);
            Text = "右键菜单工具箱 — 🔓 文件占用检测与解锁 (Unlocker)" + (UnlockerEngine.IsElevated() ? " [管理员]" : "");
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(760, 500);
            ClientSize = new Size(800, 540);
            AllowDrop = true;
            DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) =>
            {
                var arr = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (arr != null && arr.Length > 0)
                {
                    _targetPath = arr[0];
                    _txtTarget.Text = _targetPath;
                    ScanTargetAsync();
                }
            };

            // 顶部目标卡片
            var topCard = new Panel
            {
                Location = new Point(14, 12),
                Size = new Size(772, 92),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = UiTheme.CardBg
            };
            topCard.Paint += (s, e) => UiTheme.DrawRoundedBorder(e.Graphics, topCard.ClientRectangle, UiTheme.CardBorder, 6);

            var lblTitle = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(420, 22),
                Font = UiTheme.FontBold(10.5F),
                ForeColor = UiTheme.Primary,
                Text = "🔓 文件 / 文件夹占用检测与解锁（支持直接拖入目标）"
            };

            _lblBadge = new Label
            {
                Location = new Point(628, 10),
                Size = new Size(130, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = UiTheme.FontBold(8.5F),
                BackColor = UiTheme.PrimarySoft,
                ForeColor = UiTheme.Primary,
                Text = "等待检测"
            };

            _txtTarget = new TextBox
            {
                Location = new Point(14, 38),
                Size = new Size(518, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Text = _targetPath
            };

            var btnPickFile = UiTheme.CreateButton("选文件", 540, 37, 68, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickFile.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPickFile.Click += (s, e) =>
            {
                using (var ofd = new OpenFileDialog { Title = "选择被占用的文件" })
                {
                    if (ofd.ShowDialog(this) == DialogResult.OK)
                    {
                        _targetPath = ofd.FileName;
                        _txtTarget.Text = _targetPath;
                        ScanTargetAsync();
                    }
                }
            };

            var btnPickDir = UiTheme.CreateButton("选目录", 614, 37, 68, 26, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            btnPickDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnPickDir.Click += (s, e) =>
            {
                string dir = FolderPicker.PickFolder("选择要检测占用的文件夹");
                if (!string.IsNullOrEmpty(dir))
                {
                    _targetPath = dir;
                    _txtTarget.Text = _targetPath;
                    ScanTargetAsync();
                }
            };

            _btnRescan = UiTheme.CreateButton("🔄 检测", 688, 37, 70, 26, UiTheme.Primary, Color.White, true);
            _btnRescan.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRescan.Click += (s, e) =>
            {
                _targetPath = _txtTarget.Text.Trim().Trim('"');
                ScanTargetAsync();
            };

            _lblSummary = new Label
            {
                Location = new Point(14, 67),
                Size = new Size(744, 18),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.3F),
                ForeColor = UiTheme.TextSub,
                Text = "基于 Windows Restart Manager 官方接口，无需内核驱动即可精准识别占用进程。"
            };

            topCard.Controls.AddRange(new Control[]
            {
                lblTitle, _lblBadge, _txtTarget, btnPickFile, btnPickDir, _btnRescan, _lblSummary
            });

            // 占用进程列表
            _listView = new DoubleBufferedListView
            {
                Location = new Point(14, 114),
                Size = new Size(772, 326),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = View.Details,
                CheckBoxes = true,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            _listView.Columns.Add("进程名", 148, HorizontalAlignment.Left);
            _listView.Columns.Add("PID", 66, HorizontalAlignment.Right);
            _listView.Columns.Add("应用描述", 180, HorizontalAlignment.Left);
            _listView.Columns.Add("类型", 92, HorizontalAlignment.Center);
            _listView.Columns.Add("进程路径", 268, HorizontalAlignment.Left);

            // 底部动作按钮
            int btnY = 450;
            _btnKillSelected = UiTheme.CreateButton("⚡ 结束勾选进程", 14, btnY, 128, 34, UiTheme.Danger, Color.White, true);
            _btnKillSelected.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnKillSelected.Click += OnKillSelectedClick;

            _btnUnlockRecycle = UiTheme.CreateButton("🗑 解锁并移入回收站", 150, btnY, 152, 34, UiTheme.Primary, Color.White, true);
            _btnUnlockRecycle.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnUnlockRecycle.Click += (s, e) => UnlockAndDelete(false);

            _btnUnlockPermDel = UiTheme.CreateButton("💥 强制彻底删除", 310, btnY, 122, 34, UiTheme.DangerSoft, UiTheme.Danger, false);
            _btnUnlockPermDel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnUnlockPermDel.Click += (s, e) => UnlockAndDelete(true);

            _btnRename = UiTheme.CreateButton("✏ 重命名", 440, btnY, 82, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnRename.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRename.Click += OnRenameClick;

            _btnOpenProcDir = UiTheme.CreateButton("📂 定位进程", 530, btnY, 96, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnOpenProcDir.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnOpenProcDir.Click += OnLocateProcessClick;

            _btnElevate = UiTheme.CreateButton("🛡 管理员重检", 674, btnY, 112, 34, UiTheme.WarningSoft, UiTheme.Warning, true);
            _btnElevate.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _btnElevate.Visible = !UnlockerEngine.IsElevated();
            _btnElevate.Click += OnElevateClick;

            _lblStatus = new Label
            {
                Location = new Point(16, 496),
                Size = new Size(768, 22),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Font = UiTheme.FontRegular(8.5F),
                ForeColor = UiTheme.TextSub,
                Text = "就绪"
            };

            Controls.AddRange(new Control[]
            {
                topCard, _listView, _btnKillSelected, _btnUnlockRecycle, _btnUnlockPermDel,
                _btnRename, _btnOpenProcDir, _btnElevate, _lblStatus
            });
        }

        void ScanTargetAsync()
        {
            string target = _targetPath;
            if (string.IsNullOrEmpty(target) || (!File.Exists(target) && !Directory.Exists(target)))
            {
                _lblBadge.Text = "目标不存在";
                _lblBadge.BackColor = UiTheme.WarningSoft;
                _lblBadge.ForeColor = UiTheme.Warning;
                _lblStatus.Text = "请选择有效的本地文件或文件夹。";
                return;
            }

            _btnRescan.Enabled = false;
            _lblBadge.Text = "扫描中...";
            _lblBadge.BackColor = UiTheme.PrimarySoft;
            _lblBadge.ForeColor = UiTheme.Primary;
            _lblStatus.ForeColor = UiTheme.Primary;
            _lblStatus.Text = "正在通过 Windows Restart Manager 扫描占用进程...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                int scanned;
                bool truncated;
                string warning;
                var list = UnlockerEngine.FindLockingProcesses(target, out scanned, out truncated, out warning);
                bool isDir = Directory.Exists(target);
                UiInvoke(() =>
                {
                    _locks = list;
                    _listView.BeginUpdate();
                    _listView.Items.Clear();
                    foreach (var p in list)
                    {
                        var lvi = new ListViewItem(p.ProcessName + (p.IsCritical ? " [系统关键]" : ""))
                        {
                            Tag = p,
                            Checked = !p.IsCritical, // 非系统关键进程默认勾选，系统进程默认不勾防误杀！
                            ForeColor = p.IsCritical ? UiTheme.Danger : UiTheme.TextMain
                        };
                        lvi.SubItems.Add(p.Pid.ToString());
                        lvi.SubItems.Add(p.AppDescription ?? "");
                        lvi.SubItems.Add(p.AppType ?? "");
                        lvi.SubItems.Add(string.IsNullOrEmpty(p.ExePath) ? "(需要管理员权限查看路径)" : p.ExePath);
                        _listView.Items.Add(lvi);
                    }
                    _listView.EndUpdate();

                    _btnRescan.Enabled = true;
                    string truncNote = truncated ? "（目录较大，已抽样前 " + scanned + " 个文件）" : "";
                    if (list.Count == 0)
                    {
                        _lblBadge.Text = string.IsNullOrEmpty(warning) ? "✔ 未发现占用" : "⚠ 扫描受限";
                        _lblBadge.BackColor = string.IsNullOrEmpty(warning) ? UiTheme.SuccessSoft : UiTheme.WarningSoft;
                        _lblBadge.ForeColor = string.IsNullOrEmpty(warning) ? UiTheme.Success : UiTheme.Warning;
                        if (!string.IsNullOrEmpty(warning))
                        {
                            _lblSummary.Text = string.Format("扫描遇到系统接口提示：{0}。若仍无法删除，可点右下角「🛡 管理员重检」。", warning);
                            _lblStatus.ForeColor = UiTheme.Warning;
                            _lblStatus.Text = "部分路径检测受限：" + warning;
                        }
                        else
                        {
                            _lblSummary.Text = isDir
                                ? string.Format("已扫描 {0} 个文件{1}，未检测到文件锁。注意：若文件夹被终端/程序工作目录(CWD)占用，关闭对应窗口即可；或点「🛡 管理员重检」。", scanned, truncNote)
                                : string.Format("已扫描 {0} 个文件，未检测到普通用户进程锁定。若仍无法删除，可点右下角「🛡 管理员重检」。", scanned);
                            _lblStatus.ForeColor = UiTheme.Success;
                            _lblStatus.Text = "当前未发现文件锁，可直接尝试删除或重命名。";
                        }
                    }
                    else
                    {
                        _lblBadge.Text = string.Format("🔒 {0} 个占用进程", list.Count);
                        _lblBadge.BackColor = UiTheme.DangerSoft;
                        _lblBadge.ForeColor = UiTheme.Danger;
                        _lblSummary.Text = string.Format("已扫描 {0} 个文件{1}，发现 {2} 个占用进程（普通进程已自动勾选，系统关键进程默认不勾选以防误杀）。",
                            scanned, truncNote, list.Count);
                        _lblStatus.ForeColor = UiTheme.Danger;
                        _lblStatus.Text = "请确认勾选列表后，点击「结束勾选进程」或直接「解锁并移入回收站」。";
                    }
                });
            });
        }

        List<LockingProcessInfo> GetCheckedProcesses()
        {
            var res = new List<LockingProcessInfo>();
            foreach (ListViewItem lvi in _listView.CheckedItems)
            {
                var p = lvi.Tag as LockingProcessInfo;
                if (p != null) res.Add(p);
            }
            return res;
        }

        bool KillCheckedProcessesInteractive()
        {
            var chosen = GetCheckedProcesses();
            if (chosen.Count == 0) return true;

            bool hasCritical = false;
            foreach (var p in chosen) if (p.IsCritical) hasCritical = true;

            string warn = hasCritical
                ? "⚠ 警告：您勾选了系统关键进程（如 explorer.exe），强行结束可能导致桌面闪烁或程序数据丢失！\n确定继续结束吗？"
                : string.Format("确定结束勾选的 {0} 个占用进程吗？（未保存的工作请先保存）", chosen.Count);

            if (MessageBox.Show(warn, "确认结束占用进程", MessageBoxButtons.YesNo,
                hasCritical ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.Yes)
                return false;

            int ok = 0;
            var errs = new List<string>();
            foreach (var p in chosen)
            {
                string err;
                if (UnlockerEngine.TryKillProcess(p.Pid, out err)) ok++;
                else errs.Add(string.Format("{0} (PID {1}): {2}", p.ProcessName, p.Pid, err));
            }
            Thread.Sleep(250);

            if (errs.Count > 0)
            {
                ModernDialog.Show(this, "部分进程结束失败",
                    string.Format("成功结束 {0} 个，失败 {1} 个（可尝试点击「🛡 管理员重检」）：\n\n{2}",
                        ok, errs.Count, string.Join("\n", errs.ToArray())),
                    ModernDialogType.Warning);
                return false;
            }
            return true;
        }

        void OnKillSelectedClick(object sender, EventArgs e)
        {
            if (GetCheckedProcesses().Count == 0)
            {
                ModernDialog.Show(this, "未勾选进程", "请先勾选要结束的占用进程。", ModernDialogType.Info);
                return;
            }
            if (KillCheckedProcessesInteractive())
            {
                _lblStatus.ForeColor = UiTheme.Success;
                _lblStatus.Text = "✔ 已结束占用进程，正在复检...";
                ScanTargetAsync();
            }
        }

        void UnlockAndDelete(bool permanent)
        {
            string target = _txtTarget.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(target) || (!File.Exists(target) && !Directory.Exists(target)))
            {
                ModernDialog.Show(this, "目标不存在", "文件或文件夹已不存在。", ModernDialogType.Info);
                return;
            }

            string actionLabel = permanent ? "彻底永久删除（不可恢复）" : "移入回收站";
            if (MessageBox.Show(string.Format("确定解锁并将以下目标{0}吗？\n\n{1}", actionLabel, target),
                "确认删除", MessageBoxButtons.YesNo, permanent ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var checkedProcs = GetCheckedProcesses();
            if (checkedProcs.Count == 0 && _locks != null && _locks.Count > 0)
            {
                if (MessageBox.Show(
                    "列表中仍有未勾选的占用进程（通常是系统关键进程，如 explorer）。\n不结束它们直接删除可能会失败。\n\n确定仍要直接尝试删除吗？",
                    "仍有未解锁进程", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
            }

            if (checkedProcs.Count > 0 && !KillCheckedProcessesInteractive())
                return;

            try
            {
                if (permanent) UnlockerEngine.DeletePermanently(target);
                else UnlockerEngine.DeleteToRecycleBin(target);

                _lblBadge.Text = "✔ 已删除";
                _lblBadge.BackColor = UiTheme.SuccessSoft;
                _lblBadge.ForeColor = UiTheme.Success;
                _lblStatus.ForeColor = UiTheme.Success;
                _lblStatus.Text = "✔ 已成功" + actionLabel + "：" + Path.GetFileName(target.TrimEnd('\\'));
                _listView.Items.Clear();
            }
            catch (Exception ex)
            {
                ModernDialog.Show(this, "删除失败",
                    ex.Message + "\n\n提示：如果是受保护进程或系统权限锁定，请点击右下角「🛡 管理员重检」后再试。",
                    ModernDialogType.Error);
                ScanTargetAsync();
            }
        }

        void OnRenameClick(object sender, EventArgs e)
        {
            string target = _txtTarget.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(target) || (!File.Exists(target) && !Directory.Exists(target))) return;

            string curName = Path.GetFileName(target.TrimEnd('\\'));
            string newName = PromptSimpleInput("重命名目标", "请输入新名称：", curName);
            if (string.IsNullOrEmpty(newName) || newName == curName) return;

            if (GetCheckedProcesses().Count > 0 && !KillCheckedProcessesInteractive()) return;

            try
            {
                string parent = Path.GetDirectoryName(target.TrimEnd('\\'));
                string dest = Path.Combine(parent, newName);
                if (File.Exists(target)) File.Move(target, dest);
                else Directory.Move(target, dest);

                _targetPath = dest;
                _txtTarget.Text = dest;
                _lblStatus.ForeColor = UiTheme.Success;
                _lblStatus.Text = "✔ 重命名成功：" + newName;
                ScanTargetAsync();
            }
            catch (Exception ex)
            {
                ModernDialog.Show(this, "重命名失败", ex.Message, ModernDialogType.Error);
            }
        }

        void OnLocateProcessClick(object sender, EventArgs e)
        {
            if (_listView.SelectedItems.Count == 0) return;
            var p = _listView.SelectedItems[0].Tag as LockingProcessInfo;
            if (p != null && !string.IsNullOrEmpty(p.ExePath) && File.Exists(p.ExePath))
            {
                try { Process.Start("explorer.exe", "/select,\"" + p.ExePath + "\""); } catch { }
            }
            else
            {
                ModernDialog.Show(this, "无法定位", "未能获取该进程的可执行文件路径（可能需要管理员权限）。", ModernDialogType.Info);
            }
        }

        void OnElevateClick(object sender, EventArgs e)
        {
            try
            {
                string arg = string.IsNullOrEmpty(_targetPath) ? "--unlock" : ("--unlock " + FastCopyBridge.QuoteArg(_targetPath));
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, arg)
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Close();
            }
            catch { }
        }

        string PromptSimpleInput(string title, string prompt, string defaultVal)
        {
            using (var dlg = new Form())
            {
                UiTheme.ApplyFormBase(dlg);
                dlg.Text = title;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(400, 126);

                var lbl = new Label { Location = new Point(14, 14), Size = new Size(372, 20), Text = prompt };
                var txt = new TextBox { Location = new Point(14, 40), Size = new Size(372, 24), Text = defaultVal };
                var btnOk = UiTheme.CreateButton("确定", 216, 78, 80, 30, UiTheme.Primary, Color.White, true);
                btnOk.DialogResult = DialogResult.OK;
                var btnCancel = UiTheme.CreateButton("取消", 306, 78, 80, 30, UiTheme.BtnNeutral, UiTheme.TextMain, false);
                btnCancel.DialogResult = DialogResult.Cancel;

                dlg.Controls.AddRange(new Control[] { lbl, txt, btnOk, btnCancel });
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                return dlg.ShowDialog(this) == DialogResult.OK ? txt.Text.Trim() : null;
            }
        }

        void UiInvoke(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }
    }
}
