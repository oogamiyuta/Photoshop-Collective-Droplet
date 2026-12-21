Imports System.IO
Imports System.Diagnostics
Imports System.Speech.Synthesis
Imports System.Threading
Imports System.Threading.Tasks

Public Class Form1
    Private synthesizer As New SpeechSynthesizer()
    Private settingsFile As String = Path.Combine(Application.UserAppDataPath, "settings.csv")
    Private presetStore As PresetStore
    Private completionStore As CompletionStore
    Private ReadOnly jobQueue As New FolderJobQueue()
    Private ReadOnly queueGate As New SemaphoreSlim(1, 1)
    Private watcher As FileSystemWatcher
    Private watchTimer As System.Windows.Forms.Timer
    Private ReadOnly pendingWatchFolders As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly stabilityCheckers As New Dictionary(Of String, StabilityChecker)(StringComparer.OrdinalIgnoreCase)

    ' 動的追加コントロール(ジョブプリセット・監視モード)
    Private presetCombo As ComboBox
    Private btnPresetSave As Button
    Private btnPresetDelete As Button
    Private txtInputFolder As TextBox
    Private btnBrowseInput As Button
    Private txtExtensions As TextBox
    Private chkSubfolders As CheckBox
    Private chkWatch As CheckBox
    Private chkForce As CheckBox
    Private btnDryRun As Button
    Private btnProgress As Button
    Private lastProgressReport As ProgressReport

    Private Sub Form1_Load(sender As Object, e As EventArgs) Handles MyBase.Load
        presetStore = New PresetStore(Path.Combine(Application.UserAppDataPath, "job-presets.json"))
        completionStore = New CompletionStore(Path.Combine(Application.UserAppDataPath, "completion-records.json"))
        BuildExtraControls()
        LoadPaths()
        RefreshPresetCombo()
    End Sub

    Private Sub BuildExtraControls()
        ' 既存コントロールを下へずらして2行分の操作欄を確保する
        Label1.Location = New Point(2, 78)
        ListBox2.Location = New Point(0, 96)
        ListBox2.Height = 58
        Label2.Location = New Point(2, 158)
        Height = 620
        Width = Math.Max(Width, 930)

        Dim lblPreset As New Label With {.Text = "ジョブプリセット", .Location = New Point(2, 28), .AutoSize = True}
        presetCombo = New ComboBox With {.Location = New Point(105, 25), .Size = New Size(200, 23),
            .DropDownStyle = ComboBoxStyle.DropDownList}
        AddHandler presetCombo.SelectedIndexChanged, AddressOf PresetCombo_SelectedIndexChanged
        btnPresetSave = New Button With {.Text = "プリセット保存", .Location = New Point(310, 24), .Size = New Size(95, 23)}
        AddHandler btnPresetSave.Click, AddressOf BtnPresetSave_Click
        btnPresetDelete = New Button With {.Text = "プリセット削除", .Location = New Point(410, 24), .Size = New Size(95, 23)}
        AddHandler btnPresetDelete.Click, AddressOf BtnPresetDelete_Click
        chkWatch = New CheckBox With {.Text = "入力フォルダ監視(自動開始)", .Location = New Point(515, 26), .AutoSize = True}
        AddHandler chkWatch.CheckedChanged, AddressOf ChkWatch_CheckedChanged
        chkForce = New CheckBox With {.Text = "完了済みも再処理", .Location = New Point(685, 26), .AutoSize = True}

        Dim lblInput As New Label With {.Text = "入力フォルダ", .Location = New Point(2, 54), .AutoSize = True}
        txtInputFolder = New TextBox With {.Location = New Point(80, 51), .Size = New Size(330, 23)}
        btnBrowseInput = New Button With {.Text = "参照", .Location = New Point(415, 50), .Size = New Size(50, 23)}
        AddHandler btnBrowseInput.Click, AddressOf BtnBrowseInput_Click
        Dim lblExt As New Label With {.Text = "対象拡張子", .Location = New Point(475, 54), .AutoSize = True}
        txtExtensions = New TextBox With {.Location = New Point(545, 51), .Size = New Size(140, 23),
            .Text = ".png;.jpg;.jpeg;.tiff;.bmp"}
        chkSubfolders = New CheckBox With {.Text = "サブフォルダ含む", .Location = New Point(690, 53),
            .AutoSize = True, .Checked = True}

        btnDryRun = New Button With {.Text = "ドライラン", .Location = New Point(810, 50), .Size = New Size(80, 23)}
        AddHandler btnDryRun.Click, AddressOf BtnDryRun_Click
        btnProgress = New Button With {.Text = "進捗・再実行", .Location = New Point(825, 24), .Size = New Size(100, 23)}
        AddHandler btnProgress.Click, AddressOf BtnProgress_Click
        Width = Math.Max(Width, 960)

        Controls.AddRange({lblPreset, presetCombo, btnPresetSave, btnPresetDelete, chkWatch, chkForce,
                           lblInput, txtInputFolder, btnBrowseInput, lblExt, txtExtensions, chkSubfolders, btnDryRun,
                           btnProgress})

        watchTimer = New System.Windows.Forms.Timer With {.Interval = 2000}
        AddHandler watchTimer.Tick, AddressOf WatchTimer_Tick
    End Sub

    Private Function CurrentExtensions() As List(Of String)
        Dim exts = DropletJobLogic.NormalizeExtensions(If(txtExtensions Is Nothing, "", txtExtensions.Text))
        If exts.Count = 0 Then exts = DropletJobLogic.NormalizeExtensions(".png;.jpg;.jpeg;.tiff;.bmp")
        Return exts
    End Function

    Private Sub RefreshPresetCombo(Optional selectName As String = Nothing)
        presetCombo.Items.Clear()
        For Each p In presetStore.Presets
            presetCombo.Items.Add(p.Name)
        Next
        If selectName IsNot Nothing Then
            Dim idx = presetCombo.Items.IndexOf(selectName)
            If idx >= 0 Then presetCombo.SelectedIndex = idx
        End If
    End Sub

    Private Sub PresetCombo_SelectedIndexChanged(sender As Object, e As EventArgs)
        If presetCombo.SelectedItem Is Nothing Then Return
        Dim preset = presetStore.Find(presetCombo.SelectedItem.ToString())
        If preset Is Nothing Then Return
        If Not ComboBox1.Items.Contains(preset.DropletPath) Then
            ComboBox1.Items.Add(preset.DropletPath)
            SavePaths()
        End If
        ComboBox1.SelectedItem = preset.DropletPath
        txtInputFolder.Text = preset.InputFolder
        txtExtensions.Text = preset.Extensions
        chkSubfolders.Checked = preset.IncludeSubfolders
        Log($"プリセットを切り替えました: {preset.Name}")
    End Sub

    Private Sub BtnPresetSave_Click(sender As Object, e As EventArgs)
        If ComboBox1.SelectedItem Is Nothing Then
            MessageBox.Show("ドロップレットを選択してください。", "プリセット保存")
            Return
        End If
        Dim defaultName = If(presetCombo.SelectedItem IsNot Nothing,
                             presetCombo.SelectedItem.ToString(),
                             Path.GetFileNameWithoutExtension(ComboBox1.SelectedItem.ToString()))
        Dim name = Microsoft.VisualBasic.Interaction.InputBox(
            "プリセット名を入力してください。", "プリセット保存", defaultName)
        If String.IsNullOrWhiteSpace(name) Then Return
        presetStore.Upsert(New JobPreset With {
            .Name = name.Trim(),
            .DropletPath = ComboBox1.SelectedItem.ToString(),
            .InputFolder = txtInputFolder.Text.Trim(),
            .Extensions = txtExtensions.Text.Trim(),
            .IncludeSubfolders = chkSubfolders.Checked})
        RefreshPresetCombo(name.Trim())
        Log($"プリセットを保存しました: {name.Trim()}")
    End Sub

    Private Sub BtnPresetDelete_Click(sender As Object, e As EventArgs)
        If presetCombo.SelectedItem Is Nothing Then Return
        Dim name = presetCombo.SelectedItem.ToString()
        If MessageBox.Show($"プリセット「{name}」を削除しますか?", "プリセット削除",
                           MessageBoxButtons.YesNo) <> DialogResult.Yes Then Return
        presetStore.Remove(name)
        RefreshPresetCombo()
        Log($"プリセットを削除しました: {name}")
    End Sub

    Private Sub BtnBrowseInput_Click(sender As Object, e As EventArgs)
        Using fbd As New FolderBrowserDialog()
            fbd.Description = "入力フォルダを選択"
            If Directory.Exists(txtInputFolder.Text) Then fbd.SelectedPath = txtInputFolder.Text
            If fbd.ShowDialog() = DialogResult.OK Then
                txtInputFolder.Text = fbd.SelectedPath
                If Not ListBox1.Items.Contains(fbd.SelectedPath) Then
                    ListBox1.Items.Add(fbd.SelectedPath)
                End If
            End If
        End Using
    End Sub

    Private Sub Log(message As String)
        ListBox2.Items.Add($"{Now():yyyy/MM/dd HH:mm:ss} {message}")
        ListBox2.SelectedIndex = ListBox2.Items.Count - 1
    End Sub

    Private Sub LoadPaths()
        ComboBox1.Items.Clear()
        If File.Exists(settingsFile) Then
            Dim lines = File.ReadAllLines(settingsFile)
            For Each line In lines
                ComboBox1.Items.Add(line)
            Next
        End If
        If ComboBox1.Items.Count > 0 Then ComboBox1.SelectedIndex = 0
    End Sub

    Private Sub SavePaths()
        File.WriteAllLines(settingsFile, ComboBox1.Items.Cast(Of String)())
    End Sub

    Private Sub BtnAddPath_Click(sender As Object, e As EventArgs) Handles BtnAddPath.Click
        Using ofd As New OpenFileDialog()
            ofd.Filter = "ドロップレット (*.exe)|*.exe"
            ofd.Title = "追加するドロップレットファイルを選択"
            If ofd.ShowDialog() = DialogResult.OK Then
                If Not ComboBox1.Items.Contains(ofd.FileName) Then
                    ComboBox1.Items.Add(ofd.FileName)
                    SavePaths()
                End If
            End If
        End Using
    End Sub

    Private Sub BtnRemovePath_Click(sender As Object, e As EventArgs) Handles BtnRemovePath.Click
        If ComboBox1.SelectedIndex >= 0 Then
            ComboBox1.Items.RemoveAt(ComboBox1.SelectedIndex)
            SavePaths()
        End If
    End Sub

    Private Sub ListBox1_DragDrop(sender As Object, e As DragEventArgs) Handles ListBox1.DragDrop
        Dim files As String() = CType(e.Data.GetData(DataFormats.FileDrop), String())
        For Each file In files
            If Directory.Exists(file) Then
                ListBox1.Items.Add(file) ' フォルダーもリストに追加
            ElseIf IsImageFile(file) Then
                ListBox1.Items.Add(file)
            End If
        Next
    End Sub

    Private Sub ListBox1_DragEnter(sender As Object, e As DragEventArgs) Handles ListBox1.DragEnter
        If e.Data.GetDataPresent(DataFormats.FileDrop) Then
            e.Effect = DragDropEffects.Copy
        Else
            e.Effect = DragDropEffects.None
        End If
    End Sub


    ' ドライラン: 実行処理を呼ばず、対象ファイルと対象外(理由付き)を表形式で表示する
    Private Sub BtnProgress_Click(sender As Object, e As EventArgs)
        If lastProgressReport Is Nothing Then
            MessageBox.Show("まだ処理を実行していません。処理後に進捗が表示されます。", "進捗・再実行")
            Return
        End If
        ShowProgress(lastProgressReport)
    End Sub

    Private Sub ShowProgress(report As ProgressReport)
        Using dlg As New Form With {.Text = $"進捗 - 完了 {report.CompletedCount}/{report.Total} 件 / 失敗 {report.FailedCount} 件 / 未処理 {report.UnprocessedCount} 件",
            .Width = 1000, .Height = 560, .StartPosition = FormStartPosition.CenterParent}
            Dim grid As New DataGridView With {.Dock = DockStyle.Fill, .ReadOnly = True,
                .AllowUserToAddRows = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
            grid.ColumnCount = 3
            grid.Columns(0).HeaderText = "ファイル"
            grid.Columns(1).HeaderText = "状態"
            grid.Columns(2).HeaderText = "理由"
            For Each item In report.Items
                grid.Rows.Add(item.FilePath, DropletProgressLogic.StatusText(item.Status), item.Reason)
            Next
            Dim saveBtn As New Button With {.Text = "再実行リストCSVを保存", .Width = 180}
            AddHandler saveBtn.Click, Sub()
                                          Using sfd As New SaveFileDialog With {.Filter = "CSVファイル|*.csv", .FileName = "retry-list.csv"}
                                              If sfd.ShowDialog(dlg) = DialogResult.OK Then
                                                  File.WriteAllText(sfd.FileName, DropletProgressLogic.BuildProgressCsv(report, True))
                                              End If
                                          End Using
                                      End Sub
            Dim closeBtn As New Button With {.Text = "閉じる", .DialogResult = DialogResult.Cancel, .Width = 110}
            Dim panel As New FlowLayoutPanel With {.Dock = DockStyle.Bottom, .Height = 40, .FlowDirection = FlowDirection.RightToLeft}
            panel.Controls.Add(closeBtn)
            panel.Controls.Add(saveBtn)
            dlg.Controls.Add(grid)
            dlg.Controls.Add(panel)
            dlg.CancelButton = closeBtn
            dlg.ShowDialog(Me)
        End Using
    End Sub

    Private Sub BtnDryRun_Click(sender As Object, e As EventArgs)
        Dim items = ListBox1.Items.Cast(Of String)().ToList()
        If items.Count = 0 AndAlso Directory.Exists(txtInputFolder.Text.Trim()) Then
            items.Add(txtInputFolder.Text.Trim())
        End If
        If items.Count = 0 Then
            MessageBox.Show("対象がありません。画像・フォルダを追加するか入力フォルダを指定してください。", "ドライラン")
            Return
        End If
        Dim summary = DropletJobLogic.BuildDryRun(items, CurrentExtensions(), chkSubfolders.Checked)
        ShowDryRun(summary)
        Log($"ドライラン: 対象 {summary.TargetCount} 件 / 合計 {summary.TotalSizeBytes:N0} バイト / 対象外 {summary.ExcludedCount} 件")
    End Sub

    Private Sub ShowDryRun(summary As DryRunSummary)
        Using dlg As New Form With {.Text = $"ドライラン(実行しません) - 対象 {summary.TargetCount} 件 / 合計容量 {summary.TotalSizeBytes:N0} バイト / 対象外 {summary.ExcludedCount} 件",
            .Width = 1000, .Height = 560, .StartPosition = FormStartPosition.CenterParent}
            Dim grid As New DataGridView With {.Dock = DockStyle.Fill, .ReadOnly = True,
                .AllowUserToAddRows = False, .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill}
            grid.ColumnCount = 4
            grid.Columns(0).HeaderText = "ファイル"
            grid.Columns(1).HeaderText = "対象/対象外"
            grid.Columns(2).HeaderText = "容量(バイト)"
            grid.Columns(3).HeaderText = "対象外の理由"
            For Each f In summary.TargetFiles
                grid.Rows.Add(f.FilePath, "対象", f.SizeBytes, "")
            Next
            For Each f In summary.ExcludedFiles
                grid.Rows.Add(f.FilePath, "対象外", f.SizeBytes, f.ExcludeReason)
            Next
            Dim closeBtn As New Button With {.Text = "閉じる", .DialogResult = DialogResult.Cancel, .Width = 110}
            Dim panel As New FlowLayoutPanel With {.Dock = DockStyle.Bottom, .Height = 40, .FlowDirection = FlowDirection.RightToLeft}
            panel.Controls.Add(closeBtn)
            dlg.Controls.Add(grid)
            dlg.Controls.Add(panel)
            dlg.CancelButton = closeBtn
            dlg.ShowDialog(Me)
        End Using
    End Sub

    Private Async Sub Button1_Click(sender As Object, e As EventArgs) Handles Button1.Click
        If ComboBox1.SelectedItem Is Nothing Then
            MessageBox.Show("ドロップレットを選択してください。", "スタート")
            Return
        End If
        Dim dropletPath As String = ComboBox1.SelectedItem.ToString()
        Dim items = ListBox1.Items.Cast(Of String)().ToList()
        If items.Count = 0 AndAlso Directory.Exists(txtInputFolder.Text.Trim()) Then
            items.Add(txtInputFolder.Text.Trim())
        End If
        Dim jobs = DropletJobLogic.BuildFolderJobs(dropletPath, items, CurrentExtensions(), chkSubfolders.Checked)
        If jobs.Count = 0 Then
            MessageBox.Show("対象ファイルがありません。画像・フォルダを追加するか入力フォルダを指定してください。", "スタート")
            Return
        End If
        For Each job In jobs
            If Not chkForce.Checked AndAlso
               completionStore.IsCompleted(job.DropletPath, job.FolderPath, job.Files.Count) Then
                Log($"完了済みのためスキップ: {job.FolderPath} ({job.Files.Count}件)")
            Else
                jobQueue.Enqueue(job)
            End If
        Next
        ListBox1.Items.Clear()
        Await ProcessQueueAsync()
    End Sub

    ' キューを直列に処理する(監視モードからの投入も同じ経路)
    Private Async Function ProcessQueueAsync() As Task
        If Not Await queueGate.WaitAsync(0) Then Return ' 既に処理中なら既存ループに任せる
        Try
            Dim job As FolderJob = Nothing
            While jobQueue.TryDequeue(job)
                Dim snapshotBefore = DropletProgressLogic.TakeSnapshot(job.Files)
                Dim ok = Await ExecuteFolderJobAsync(job)
                Dim snapshotAfter = DropletProgressLogic.TakeSnapshot(job.Files)
                Dim failedFiles As IEnumerable(Of String) = If(ok, Enumerable.Empty(Of String)(), job.Files)
                Dim report = DropletProgressLogic.BuildReport(job.Files, snapshotBefore, snapshotAfter, failedFiles)
                lastProgressReport = report
                Log($"進捗: {job.FolderPath} 完了 {report.CompletedCount}/{report.Total} 件 / 失敗 {report.FailedCount} 件 / 未処理 {report.UnprocessedCount} 件")
                Dim retryList = DropletProgressLogic.BuildRetryList(report)
                If retryList.Count > 0 Then
                    Dim retryCsvPath = Path.Combine(Application.UserAppDataPath, "retry-list.csv")
                    File.WriteAllText(retryCsvPath, DropletProgressLogic.BuildProgressCsv(report, True))
                    Log($"再実行リスト(失敗+未処理 {retryList.Count} 件)を保存しました: {retryCsvPath}")
                End If
                If ok Then
                    completionStore.MarkCompleted(job.DropletPath, job.FolderPath, job.Files.Count)
                    Log($"処理が完了しました: {job.FolderPath} ({job.Files.Count}件)")
                    SpeakNotification($"処理が完了しました: {Path.GetFileName(job.FolderPath.TrimEnd("\"c))}")
                Else
                    Log($"処理に失敗しました(完了記録なし・再実行で再開できます): {job.FolderPath}")
                End If
            End While
        Finally
            queueGate.Release()
        End Try
    End Function

    ' 引数長で分割し、各投入の終了を確認してから次へ進む直列実行
    Private Async Function ExecuteFolderJobAsync(job As FolderJob) As Task(Of Boolean)
        Dim chunks = DropletJobLogic.SplitByArgumentLength(job.Files)
        For i = 0 To chunks.Count - 1
            Log($"実行中 ({i + 1}/{chunks.Count}): {job.FolderPath} {chunks(i).Count}件")
            Dim exitCode = Await ExecuteChunkAsync(job.DropletPath, chunks(i))
            If exitCode <> 0 Then
                Log($"ドロップレットが終了コード {exitCode} で終了しました: {job.FolderPath}")
                Return False
            End If
        Next
        Return True
    End Function

    Private Async Function ExecuteChunkAsync(dropletPath As String, imageFiles As List(Of String)) As Task(Of Integer)
        Dim startInfo As New ProcessStartInfo With {
            .FileName = dropletPath,
            .Arguments = DropletJobLogic.BuildArguments(imageFiles),
            .UseShellExecute = False,
            .CreateNoWindow = True}
        Try
            Using process As New Process With {.StartInfo = startInfo}
                process.Start()
                Await Task.Run(Sub() process.WaitForExit())
                Return process.ExitCode
            End Using
        Catch ex As Exception
            Log($"コマンド実行中にエラーが発生しました: {ex.Message}")
            Return -1
        End Try
    End Function

    ' 入力フォルダ監視モード: サブフォルダ作成を検知し、コピー完了を待って自動開始
    Private Sub ChkWatch_CheckedChanged(sender As Object, e As EventArgs)
        If chkWatch.Checked Then
            StartWatching()
        Else
            StopWatching()
        End If
    End Sub

    Private Sub StartWatching()
        Dim folder = txtInputFolder.Text.Trim()
        If ComboBox1.SelectedItem Is Nothing Then
            MessageBox.Show("ドロップレットを選択してください。", "監視モード")
            chkWatch.Checked = False
            Return
        End If
        If Not Directory.Exists(folder) Then
            MessageBox.Show("入力フォルダが存在しません。", "監視モード")
            chkWatch.Checked = False
            Return
        End If
        StopWatching()
        watcher = New FileSystemWatcher(folder) With {
            .IncludeSubdirectories = True,
            .NotifyFilter = NotifyFilters.DirectoryName Or NotifyFilters.FileName Or NotifyFilters.Size,
            .EnableRaisingEvents = True}
        AddHandler watcher.Created, AddressOf Watcher_Changed
        AddHandler watcher.Changed, AddressOf Watcher_Changed
        watchTimer.Start()
        Log($"入力フォルダ監視を開始しました: {folder}")
    End Sub

    Private Sub StopWatching()
        If watcher IsNot Nothing Then
            watcher.EnableRaisingEvents = False
            watcher.Dispose()
            watcher = Nothing
        End If
        If watchTimer IsNot Nothing Then watchTimer.Stop()
        pendingWatchFolders.Clear()
        stabilityCheckers.Clear()
    End Sub

    Private Sub Watcher_Changed(sender As Object, e As FileSystemEventArgs)
        ' イベントは別スレッドのためUIスレッドへ寄せる
        BeginInvoke(Sub()
                        Dim target As String = Nothing
                        If Directory.Exists(e.FullPath) Then
                            target = e.FullPath
                        ElseIf File.Exists(e.FullPath) AndAlso IsImageFile(e.FullPath) Then
                            target = Path.GetDirectoryName(e.FullPath)
                        End If
                        If target IsNot Nothing Then pendingWatchFolders.Add(target)
                    End Sub)
    End Sub

    Private Async Sub WatchTimer_Tick(sender As Object, e As EventArgs)
        If pendingWatchFolders.Count = 0 Then Return
        Dim exts = CurrentExtensions()
        Dim ready As New List(Of String)()
        For Each folder In pendingWatchFolders.ToList()
            If Not stabilityCheckers.ContainsKey(folder) Then
                stabilityCheckers(folder) = New StabilityChecker(2)
            End If
            Dim signature = StabilityChecker.FolderSignature(folder, exts)
            If stabilityCheckers(folder).Observe(signature) AndAlso
               StabilityChecker.CanOpenAll(folder, exts) Then
                ready.Add(folder)
            End If
        Next
        For Each folder In ready
            pendingWatchFolders.Remove(folder)
            stabilityCheckers.Remove(folder)
            If ComboBox1.SelectedItem Is Nothing Then Continue For
            Dim dropletPath = ComboBox1.SelectedItem.ToString()
            Dim jobs = DropletJobLogic.BuildFolderJobs(dropletPath, {folder}, exts, chkSubfolders.Checked)
            For Each job In jobs
                If Not chkForce.Checked AndAlso
                   completionStore.IsCompleted(job.DropletPath, job.FolderPath, job.Files.Count) Then
                    Log($"監視: 完了済みのためスキップ: {job.FolderPath}")
                ElseIf jobQueue.Enqueue(job) Then
                    Log($"監視: コピー完了を確認しキューへ登録: {job.FolderPath} ({job.Files.Count}件)")
                End If
            Next
        Next
        If ready.Count > 0 Then Await ProcessQueueAsync()
    End Sub

    Private Sub Button2_Click(sender As Object, e As EventArgs) Handles Button2.Click
        ListBox1.Items.Clear()
    End Sub

    ' 音声通知を生成して再生
    Private Sub SpeakNotification(message As String)
        Try
            synthesizer.SpeakAsync(message)
        Catch ex As Exception
            Log($"音声通知の生成中にエラーが発生しました: {ex.Message}")
        End Try
    End Sub

    ' 画像ファイルかどうかを判定
    Private Function IsImageFile(file As String) As Boolean
        Return DropletJobLogic.IsTargetFile(file, CurrentExtensions())
    End Function

    Private Sub Form1_SizeChanged(sender As Object, e As EventArgs) Handles Me.SizeChanged
        ListBox2.Width = Math.Max(100, Me.Width - 16)
        ListBox1.Height = Math.Max(50, Me.Height - 230)
    End Sub

    Private Sub Form1_FormClosed(sender As Object, e As FormClosedEventArgs) Handles MyBase.FormClosed
        StopWatching()
        synthesizer.Dispose()
    End Sub
End Class
