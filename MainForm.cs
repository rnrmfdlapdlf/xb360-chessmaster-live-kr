#nullable disable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace ChessmasterKoreanPatcher
{
    // imas 패처(ImasKoreanPatcher.MainForm) 화면을 그대로 쓰고, 출력 형식 선택이 없으므로
    // [한글 패치] 버튼만 EDF 패처처럼 치트 칸 아래에 둔다.
    public sealed class MainForm : Form
    {
        private const string HomePageUrl = "https://rnrmfdlapdlf.github.io/";

        private Panel dropPanel;
        private Label sourceStatusLabel;
        private CheckBox introSkipCheckBox;
        private CheckBox chessCoachCheckBox;
        private XboxButton patchButton;
        private ThemedProgressBar progressBar;
        private TextBox statusTextBox;

        private string selectedSourcePath;
        private string selectedInputFolder;
        private readonly string assetsRoot = FindAssetsRoot(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets"));
        // xextool.exe 6.3은 Assets\Tools에 함께 들어 있다.
        private readonly string bundledXexToolPath;
        private BackgroundWorker patchWorker;

        public MainForm()
        {
            bundledXexToolPath = Path.Combine(assetsRoot, Path.Combine("Tools", "xextool.exe"));
            UiTheme.LoadTitleFont(Path.Combine(assetsRoot, Path.Combine("Fonts", "title_Medium.ttf")));

            Text = "체스마스터 라이브 한글 패치";
            Font = new Font("Malgun Gothic", 9F, FontStyle.Regular, GraphicsUnit.Point);
            BackColor = UiTheme.PageBackground;
            ForeColor = UiTheme.Text;
            // 내용에 맞춘 크기: 위쪽 막대 60 + 본문 290 + 진행률 30 + 로그 110 + 여백.
            ClientSize = new Size(900, 520);
            MinimumSize = Size;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            DoubleBuffered = true;
            ResizeRedraw = true;

            TableLayoutPanel root = new TableLayoutPanel();
            root.ColumnCount = 2;
            root.RowCount = 3;
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(18, 16, 18, 14);
            root.BackColor = Color.Transparent;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 110F));

            dropPanel = BuildDropPanel();
            root.Controls.Add(dropPanel, 0, 0);

            root.Controls.Add(BuildRightColumn(), 1, 0);

            progressBar = new ThemedProgressBar();
            progressBar.Dock = DockStyle.Fill;
            progressBar.Margin = new Padding(0, 0, 0, 4);
            progressBar.Minimum = 0;
            progressBar.Maximum = 100;
            progressBar.Value = 0;
            root.Controls.Add(progressBar, 0, 1);
            root.SetColumnSpan(progressBar, 2);

            CardPanel statusCard = new CardPanel();
            statusCard.Dock = DockStyle.Fill;
            statusCard.Margin = new Padding(0);
            statusCard.Padding = new Padding(14, 10, 10, 16);
            statusCard.FillAlpha = 255;

            statusTextBox = new TextBox();
            statusTextBox.Dock = DockStyle.Fill;
            statusTextBox.BorderStyle = BorderStyle.None;
            statusTextBox.BackColor = UiTheme.CardBackground;
            statusTextBox.ForeColor = UiTheme.Text;
            statusTextBox.ReadOnly = true;
            statusTextBox.Multiline = true;
            statusTextBox.ScrollBars = ScrollBars.Vertical;
            statusTextBox.WordWrap = false;
            statusTextBox.ShortcutsEnabled = true;
            statusTextBox.TabStop = true;
            statusTextBox.Text = "원본 패키지 파일을 넣고 [한글 패치] 버튼을 눌러 주세요.";
            statusCard.Controls.Add(statusTextBox);
            root.Controls.Add(statusCard, 0, 2);
            root.SetColumnSpan(statusCard, 2);

            // Dock 순서: 위쪽 막대를 먼저 붙이고, 본문(Fill)은 맨 앞으로 가져와 남은 공간을 채운다.
            Controls.Add(BuildTopBar());
            Controls.Add(root);
            root.BringToFront();

            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            UpdateFileStatusDisplay();
        }

        // 바탕: 게임 타이틀 화면처럼 남색→파랑 그라데이션과 오른쪽의 둥근 타일 띠.
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            UiTheme.PaintPageBackground(e.Graphics, ClientRectangle);
        }

        private Panel BuildTopBar()
        {
            Panel bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 60;
            bar.BackColor = UiTheme.TopBarBackground;
            bar.Padding = new Padding(22, 0, 18, 3);
            bar.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (SolidBrush line = new SolidBrush(UiTheme.TopBarLine))
                {
                    e.Graphics.FillRectangle(line, 0, bar.Height - 3, bar.Width, 3);
                }
            };

            BrandTitle brandTitle = new BrandTitle("체스마스터 라이브 한글패치", "v" + Application.ProductVersion, LoadBrandIcon());
            brandTitle.Dock = DockStyle.Left;
            brandTitle.Width = 520;
            brandTitle.BackColor = bar.BackColor;
            bar.Controls.Add(brandTitle);

            XboxButton homePageButton = new XboxButton("배포 사이트", XboxButtonBadge.Y, 11.5F);
            homePageButton.Size = new Size(160, 42);
            homePageButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            homePageButton.Click += OnHomePageButtonClick;
            bar.Controls.Add(homePageButton);
            bar.Resize += delegate
            {
                homePageButton.Location = new Point(
                    bar.ClientSize.Width - bar.Padding.Right - homePageButton.Width,
                    (bar.ClientSize.Height - bar.Padding.Bottom - homePageButton.Height) / 2);
            };

            return bar;
        }

        // 제목 옆 아이콘(Resources\brand-icon.png)을 실행 파일 안에서 읽는다.
        private static Image LoadBrandIcon()
        {
            using (Stream stream = typeof(MainForm).Assembly.GetManifestResourceStream("ChessmasterKoreanPatcher.BrandIcon.png"))
            {
                if (stream == null)
                {
                    return null;
                }

                using (Image image = Image.FromStream(stream))
                {
                    return new Bitmap(image);
                }
            }
        }

        private void OnHomePageButtonClick(object sender, EventArgs e)
        {
            try
            {
                Process.Start(HomePageUrl);
            }
            catch (Exception ex)
            {
                SetStatus("배포 사이트를 열 수 없습니다: " + HomePageUrl + Environment.NewLine + ex.Message);
            }
        }

        private Panel BuildDropPanel()
        {
            CardPanel panel = new CardPanel();
            panel.AllowDrop = true;
            panel.Dock = DockStyle.Fill;
            panel.Margin = new Padding(0, 0, 14, 14);
            panel.Cursor = Cursors.Hand;

            TableLayoutPanel inner = new TableLayoutPanel();
            inner.ColumnCount = 1;
            inner.RowCount = 6;
            inner.Dock = DockStyle.Fill;
            inner.BackColor = Color.Transparent;
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 12F));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 130F));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 18F));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            panel.Controls.Add(inner);
            panel.Controls.Add(new PillLabel("원본 파일"));

            DropZone dropZone = new DropZone(
                "게임 파일을 여기에 드래그 & 드롭",
                "Chessmaster LIVE 패키지 파일 지원 (클릭해서 파일 선택)");
            dropZone.Dock = DockStyle.Fill;
            dropZone.Margin = new Padding(0);
            inner.Controls.Add(dropZone, 0, 1);

            sourceStatusLabel = CreateFileStatusLabel();
            inner.Controls.Add(sourceStatusLabel, 0, 3);

            AttachDropPanelHandlers(panel);

            return panel;
        }

        private Label CreateFileStatusLabel()
        {
            Label label = new Label();
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.AutoEllipsis = true;
            label.UseMnemonic = false;
            label.Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold, GraphicsUnit.Point);
            label.BackColor = Color.Transparent;
            label.Margin = new Padding(0);
            return label;
        }

        private void AttachDropPanelHandlers(Control control)
        {
            control.AllowDrop = true;
            control.Click += OnDropPanelClick;
            control.DragEnter += OnDragEnter;
            control.DragDrop += OnDragDrop;
            foreach (Control child in control.Controls)
            {
                AttachDropPanelHandlers(child);
            }
        }

        // 오른쪽 열: 패치 옵션 카드, 그 아래 [한글 패치] 버튼(EDF 패처와 같은 자리).
        private Control BuildRightColumn()
        {
            TableLayoutPanel column = new TableLayoutPanel();
            column.ColumnCount = 1;
            column.RowCount = 2;
            column.Dock = DockStyle.Fill;
            column.Margin = new Padding(0, 0, 0, 14);
            column.BackColor = Color.Transparent;
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 64F));

            column.Controls.Add(BuildOptionsPanel(), 0, 0);

            patchButton = new XboxButton("한글 패치", XboxButtonBadge.None, 15F);
            patchButton.Dock = DockStyle.Fill;
            patchButton.Margin = new Padding(0);
            patchButton.Enabled = false;
            patchButton.Click += OnPatchButtonClick;
            column.Controls.Add(patchButton, 0, 1);

            return column;
        }

        private Panel BuildOptionsPanel()
        {
            CardPanel panel = new CardPanel();
            panel.Dock = DockStyle.Fill;
            panel.Margin = new Padding(0, 0, 0, 14);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.ColumnCount = 1;
            layout.RowCount = 6;
            layout.Dock = DockStyle.Fill;
            layout.BackColor = Color.Transparent;
            float sectionHeight = 28F;
            float optionHeight = 26F;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 4F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, sectionHeight));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, optionHeight));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, optionHeight));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            panel.Controls.Add(layout);
            panel.Controls.Add(new PillLabel("패치 옵션"));

            layout.Controls.Add(CreateSectionLabel("치트", false), 0, 1);

            introSkipCheckBox = CreateOptionCheckBox("인트로 스킵");
            layout.Controls.Add(introSkipCheckBox, 0, 2);

            chessCoachCheckBox = CreateOptionCheckBox("체스 코치 켜기");
            layout.Controls.Add(chessCoachCheckBox, 0, 3);

            Label coachDescription = new Label();
            coachDescription.Anchor = AnchorStyles.Left;
            coachDescription.AutoSize = true;
            coachDescription.Text = "큰 실수를 두면 경고와 설명을 보여 줍니다";
            coachDescription.ForeColor = UiTheme.SubText;
            coachDescription.BackColor = Color.Transparent;
            coachDescription.Margin = new Padding(22, 0, 0, 0);
            layout.Controls.Add(coachDescription, 0, 4);

            return panel;
        }

        private SectionLabel CreateSectionLabel(string text, bool drawDivider)
        {
            SectionLabel label = new SectionLabel(text, drawDivider);
            label.Dock = DockStyle.Fill;
            label.Margin = new Padding(0);
            return label;
        }

        private CheckBox CreateOptionCheckBox(string text)
        {
            CheckBox checkBox = new CheckBox();
            checkBox.Anchor = AnchorStyles.Left;
            checkBox.AutoSize = true;
            checkBox.Text = text;
            checkBox.ForeColor = UiTheme.Text;
            checkBox.BackColor = Color.Transparent;
            checkBox.Margin = new Padding(4, 0, 0, 0);
            return checkBox;
        }

        private void OnDropPanelClick(object sender, EventArgs e)
        {
            if (patchWorker != null && patchWorker.IsBusy)
            {
                return;
            }

            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "원본 패키지 파일 선택 (58410866\\000D0000 폴더 안의 파일)";
                dialog.Filter = "All files (*.*)|*.*";
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    SelectSourceFile(dialog.FileName);
                }
            }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            string[] paths = TryGetDroppedFiles(e);
            e.Effect = paths != null && paths.Length > 0 && (File.Exists(paths[0]) || Directory.Exists(paths[0])) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            if (patchWorker != null && patchWorker.IsBusy)
            {
                return;
            }

            string[] paths = TryGetDroppedFiles(e);
            if (paths == null || paths.Length == 0 || !(File.Exists(paths[0]) || Directory.Exists(paths[0])))
            {
                SetStatus("원본 패키지 파일을 넣어 주세요.");
                return;
            }

            // 폴더를 넣으면 그 안(000D0000, 58410866\000D0000 포함)에서 원본 패키지를 찾는다.
            if (Directory.Exists(paths[0]))
            {
                string found;
                try
                {
                    found = PatchEngine.FindSourceInFolder(PatchEngine.LoadManifest(assetsRoot), paths[0]);
                }
                catch (Exception ex)
                {
                    SetStatus("오류: " + ex.Message);
                    return;
                }

                if (found == null)
                {
                    selectedSourcePath = null;
                    UpdateFileStatusDisplay();
                    SetStatus("폴더 안에서 원본 패키지를 찾지 못했습니다: " + paths[0]);
                    return;
                }

                SelectSourceFile(found, paths[0]);
                return;
            }

            SelectSourceFile(paths[0]);
        }

        private static string[] TryGetDroppedFiles(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return null;
            }

            return e.Data.GetData(DataFormats.FileDrop) as string[];
        }

        // inputFolder: 폴더를 끌어 놓았으면 그 폴더(결과는 그 이름에 _KR을 붙인 폴더), 파일이면 null.
        private void SelectSourceFile(string path, string inputFolder = null)
        {
            progressBar.Value = 0;
            string problem;
            try
            {
                problem = PatchEngine.CheckSource(PatchEngine.LoadManifest(assetsRoot), path);
            }
            catch (Exception ex)
            {
                selectedSourcePath = null;
                UpdateFileStatusDisplay();
                SetStatus("오류: " + ex.Message);
                return;
            }

            if (problem != null)
            {
                selectedSourcePath = null;
                UpdateFileStatusDisplay();
                SetStatus("지원하지 않는 파일입니다: " + problem);
                return;
            }

            selectedSourcePath = path;
            selectedInputFolder = inputFolder;
            UpdateFileStatusDisplay();
            SetStatus("파일 1개 준비됨");
        }

        private void UpdateFileStatusDisplay()
        {
            if (HasSelectedSource())
            {
                sourceStatusLabel.Text = "✅ 원본 패키지  —  " + Path.GetFileName(selectedSourcePath);
                sourceStatusLabel.ForeColor = UiTheme.Ready;
            }
            else
            {
                sourceStatusLabel.Text = "❌ (필수) 원본 패키지 (Title ID 58410866)";
                sourceStatusLabel.ForeColor = UiTheme.Missing;
            }

            bool workerBusy = patchWorker != null && patchWorker.IsBusy;
            bool hasXexTool = File.Exists(bundledXexToolPath);
            if (patchButton != null)
            {
                patchButton.Enabled = HasSelectedSource() && hasXexTool && !workerBusy;
            }
        }

        private bool HasSelectedSource()
        {
            return selectedSourcePath != null && File.Exists(selectedSourcePath);
        }

        private void OnPatchButtonClick(object sender, EventArgs e)
        {
            if (!HasSelectedSource())
            {
                SetStatus("패치할 원본 패키지를 먼저 넣어 주세요.");
                return;
            }

            string detectedXexToolVersion;
            if (!XexToolValidator.IsSupported(bundledXexToolPath, out detectedXexToolVersion))
            {
                SetStatus(String.IsNullOrEmpty(detectedXexToolVersion)
                    ? "내장 xextool.exe 6.3을 확인할 수 없습니다. Assets\\Tools 폴더를 확인해 주세요."
                    : "내장 xextool.exe가 6.3 버전이 아닙니다. 감지된 버전: " + detectedXexToolVersion);
                return;
            }

            string sourcePath = selectedSourcePath;
            string inputFolder = selectedInputFolder;
            bool introSkip = introSkipCheckBox.Checked;
            bool chessCoach = chessCoachCheckBox.Checked;
            patchButton.Enabled = false;
            introSkipCheckBox.Enabled = false;
            chessCoachCheckBox.Enabled = false;
            dropPanel.Enabled = false;
            progressBar.Value = 0;
            SetStatus("패치 실행 중...");

            patchWorker = new BackgroundWorker();
            patchWorker.WorkerReportsProgress = true;
            patchWorker.DoWork += delegate(object workerSender, DoWorkEventArgs workerArgs)
            {
                PatchEngine.Run((BackgroundWorker)workerSender, assetsRoot, sourcePath, inputFolder, introSkip, chessCoach);
            };
            patchWorker.ProgressChanged += delegate(object workerSender, ProgressChangedEventArgs progressArgs)
            {
                progressBar.Value = Math.Max(progressBar.Minimum, Math.Min(progressBar.Maximum, progressArgs.ProgressPercentage));
                PatchEngine.PatchProgressUpdate update = progressArgs.UserState as PatchEngine.PatchProgressUpdate;
                if (update != null && update.AppendToLog)
                {
                    AppendStatus(update.Message);
                }
            };
            patchWorker.RunWorkerCompleted += delegate(object workerSender, RunWorkerCompletedEventArgs completedArgs)
            {
                dropPanel.Enabled = true;
                introSkipCheckBox.Enabled = true;
                chessCoachCheckBox.Enabled = true;
                UpdateFileStatusDisplay();
                if (completedArgs.Error != null)
                {
                    ShowPatchError(completedArgs.Error);
                }
            };
            patchWorker.RunWorkerAsync();
        }

        // 게임 파일이 예상한 원본과 다르면 "원본 게임이 아닙니다."를 먼저 알리고, 자세한 이유를 덧붙인다.
        private void ShowPatchError(Exception error)
        {
            for (Exception current = error; current != null; current = current.InnerException)
            {
                if (current is GameDataException)
                {
                    AppendStatus("오류: 원본 게임이 아닙니다. 패치하지 않은 Chessmaster LIVE 원본 패키지를 넣어 주세요.");
                    AppendStatus("상세: " + current.Message);
                    return;
                }
            }

            AppendStatus("오류: " + error.Message);
        }

        private static string FindAssetsRoot(string preferredPath)
        {
            if (Directory.Exists(preferredPath))
            {
                return preferredPath;
            }

            DirectoryInfo directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                string candidate = Path.Combine(directory.FullName, "Assets");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            return preferredPath;
        }

        private void SetStatus(string message)
        {
            statusTextBox.Text = message;
            statusTextBox.SelectionStart = statusTextBox.TextLength;
            statusTextBox.SelectionLength = 0;
            statusTextBox.ScrollToCaret();
        }

        private void AppendStatus(string message)
        {
            if (String.IsNullOrEmpty(message))
            {
                return;
            }

            string[] lines = statusTextBox.Lines;
            if (lines.Length > 0 && String.Equals(lines[lines.Length - 1], message, StringComparison.Ordinal))
            {
                return;
            }

            if (statusTextBox.TextLength > 0)
            {
                statusTextBox.AppendText(Environment.NewLine);
            }
            statusTextBox.AppendText(message);
            statusTextBox.SelectionStart = statusTextBox.TextLength;
            statusTextBox.SelectionLength = 0;
            statusTextBox.ScrollToCaret();
        }
    }
}
