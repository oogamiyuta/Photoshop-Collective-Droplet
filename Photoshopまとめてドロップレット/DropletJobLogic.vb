Imports System.IO
Imports System.Text.Json

' COMやUIに依存しないロジック部。selftestから直接検証できる。
Public Class JobPreset
    Public Property Name As String = ""
    Public Property DropletPath As String = ""
    Public Property InputFolder As String = ""
    Public Property Extensions As String = ".png;.jpg;.jpeg;.tiff;.bmp"
    Public Property IncludeSubfolders As Boolean = True
End Class

Public Class CompletionRecord
    Public Property DropletPath As String = ""
    Public Property FolderPath As String = ""
    Public Property FileCount As Integer
    Public Property CompletedAt As DateTime
End Class

Public Class FolderJob
    Public Property DropletPath As String = ""
    Public Property FolderPath As String = ""
    Public Property Files As New List(Of String)()
End Class

Public Class DryRunFileItem
    Public Property FilePath As String = ""
    Public Property SizeBytes As Long
    Public Property IsTarget As Boolean
    ''' <summary>対象外の理由(対象ファイルでは空)。</summary>
    Public Property ExcludeReason As String = ""
End Class

Public Class DryRunSummary
    Public Property TargetFiles As New List(Of DryRunFileItem)()
    Public Property ExcludedFiles As New List(Of DryRunFileItem)()
    Public ReadOnly Property TargetCount As Integer
        Get
            Return TargetFiles.Count
        End Get
    End Property
    Public ReadOnly Property ExcludedCount As Integer
        Get
            Return ExcludedFiles.Count
        End Get
    End Property
    Public ReadOnly Property TotalSizeBytes As Long
        Get
            Return TargetFiles.Sum(Function(f) f.SizeBytes)
        End Get
    End Property
End Class

Public Class PreRunCheckResult
    Public Property Problems As New List(Of String)()
    Public ReadOnly Property IsOk As Boolean
        Get
            Return Problems.Count = 0
        End Get
    End Property
End Class

Public Module DropletJobLogic
    Public Const DefaultMaxArgumentLength As Integer = 30000
    Public Const DefaultFolderTimeoutMinutes As Integer = 30

    Public Function IsFolderTimedOut(startedAt As DateTime, now As DateTime, timeoutMinutes As Integer) As Boolean
        Return timeoutMinutes > 0 AndAlso (now - startedAt).TotalMinutes > timeoutMinutes
    End Function

    ' 出力先の直下を記録する。拡張子が変わる保存にも対応するため全ファイルを対象にする。
    Public Function SnapshotOutputFiles(folder As String) As Dictionary(Of String, DateTime)
        Dim snapshot As New Dictionary(Of String, DateTime)(StringComparer.OrdinalIgnoreCase)
        For Each filePath In Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
            snapshot(Path.GetFileName(filePath)) = File.GetLastWriteTimeUtc(filePath)
        Next
        Return snapshot
    End Function

    ' 入力と同じ拡張子を除くファイル名を持つ出力が新規作成または更新されたかを確認する。
    Public Function FindUngeneratedFiles(files As IEnumerable(Of String),
                                         before As Dictionary(Of String, DateTime),
                                         after As Dictionary(Of String, DateTime)) As List(Of String)
        Dim changed As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For Each entry In after
            Dim previous As DateTime
            If Not before.TryGetValue(entry.Key, previous) OrElse previous <> entry.Value Then
                changed.Add(Path.GetFileNameWithoutExtension(entry.Key))
            End If
        Next
        Return files.Where(Function(f) Not changed.Contains(Path.GetFileNameWithoutExtension(f))).ToList()
    End Function

    Public Function NormalizeExtensions(text As String) As List(Of String)
        Dim result As New List(Of String)()
        If String.IsNullOrWhiteSpace(text) Then Return result
        For Each part In text.Split({";"c, ","c, " "c}, StringSplitOptions.RemoveEmptyEntries)
            Dim ext = part.Trim().ToLowerInvariant()
            If ext = "" Then Continue For
            If Not ext.StartsWith(".") Then ext = "." & ext
            If Not result.Contains(ext) Then result.Add(ext)
        Next
        Return result
    End Function

    Public Function IsTargetFile(filePath As String, extensions As IEnumerable(Of String)) As Boolean
        Dim ext = Path.GetExtension(filePath).ToLowerInvariant()
        Return extensions.Any(Function(e) String.Equals(e, ext, StringComparison.OrdinalIgnoreCase))
    End Function

    Public Function CollectFiles(folder As String, extensions As IEnumerable(Of String),
                                 includeSubfolders As Boolean) As List(Of String)
        Dim result As New List(Of String)()
        If String.IsNullOrWhiteSpace(folder) OrElse Not Directory.Exists(folder) Then Return result
        Dim exts = extensions.ToList()
        Dim opt = If(includeSubfolders, SearchOption.AllDirectories, SearchOption.TopDirectoryOnly)
        Try
            For Each f In Directory.EnumerateFiles(folder, "*", opt)
                If IsTargetFile(f, exts) Then result.Add(f)
            Next
        Catch ex As UnauthorizedAccessException
            ' アクセスできないフォルダは列挙できた分だけ返す
        Catch ex As IOException
        End Try
        result.Sort(StringComparer.OrdinalIgnoreCase)
        Return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
    End Function

    ' 投入項目(ファイル/フォルダ混在)をフォルダ単位のジョブへまとめる
    Public Function BuildFolderJobs(dropletPath As String, items As IEnumerable(Of String),
                                    extensions As IEnumerable(Of String),
                                    includeSubfolders As Boolean) As List(Of FolderJob)
        Dim groups As New Dictionary(Of String, FolderJob)(StringComparer.OrdinalIgnoreCase)
        Dim exts = extensions.ToList()
        Dim addFile = Sub(filePath As String)
                          Dim parent = Path.GetDirectoryName(filePath)
                          If String.IsNullOrEmpty(parent) Then parent = filePath
                          If Not groups.ContainsKey(parent) Then
                              groups(parent) = New FolderJob With {.DropletPath = dropletPath, .FolderPath = parent}
                          End If
                          If Not groups(parent).Files.Contains(filePath, StringComparer.OrdinalIgnoreCase) Then
                              groups(parent).Files.Add(filePath)
                          End If
                      End Sub
        For Each item In items
            If Directory.Exists(item) Then
                For Each f In CollectFiles(item, exts, includeSubfolders)
                    addFile(f)
                Next
            ElseIf File.Exists(item) AndAlso IsTargetFile(item, exts) Then
                addFile(item)
            End If
        Next
        Dim jobs = groups.Values.ToList()
        For Each j In jobs
            j.Files.Sort(StringComparer.OrdinalIgnoreCase)
        Next
        jobs.Sort(Function(a, b) String.Compare(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase))
        Return jobs
    End Function

    ' 開始前チェック(Hub 548): 実行前にドロップレット実行ファイルの実在・形式と、処理対象フォルダ(ドロップレットの保存先フォルダ)の実在をまとめて点検する。
    Public Function BuildPreRunCheck(dropletPath As String, folderPaths As IEnumerable(Of String)) As PreRunCheckResult
        Dim result As New PreRunCheckResult()
        If String.IsNullOrWhiteSpace(dropletPath) Then
            result.Problems.Add("ドロップレットが選択されていません")
        Else
            If Not dropletPath.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase) Then
                result.Problems.Add($"ドロップレットが.exeではありません: {dropletPath}")
            End If
            If Not File.Exists(dropletPath) Then
                result.Problems.Add($"ドロップレット実行ファイルが存在しません: {dropletPath}")
            End If
        End If
        If folderPaths IsNot Nothing Then
            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each folder In folderPaths
                If String.IsNullOrWhiteSpace(folder) Then Continue For
                If Not seen.Add(folder) Then Continue For
                If Not Directory.Exists(folder) Then
                    result.Problems.Add($"処理対象フォルダが存在しません: {folder}")
                End If
            Next
        End If
        Return result
    End Function

    ' ドライラン: 実行処理を呼ばず、投入項目から対象ファイルと対象外(理由付き)だけを列挙する。
    Public Function BuildDryRun(items As IEnumerable(Of String),
                                extensions As IEnumerable(Of String),
                                includeSubfolders As Boolean) As DryRunSummary
        Dim summary As New DryRunSummary()
        Dim exts = extensions.ToList()
        Dim seenTargets As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim seenExcluded As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim addFile = Sub(filePath As String)
                          Dim ext = Path.GetExtension(filePath)
                          Dim size As Long = 0
                          Try
                              size = New FileInfo(filePath).Length
                          Catch ex As IOException
                          Catch ex As UnauthorizedAccessException
                          End Try
                          If IsTargetFile(filePath, exts) Then
                              If seenTargets.Add(filePath) Then
                                  summary.TargetFiles.Add(New DryRunFileItem With {
                                      .FilePath = filePath, .SizeBytes = size, .IsTarget = True})
                              End If
                          ElseIf seenExcluded.Add(filePath) Then
                              summary.ExcludedFiles.Add(New DryRunFileItem With {
                                  .FilePath = filePath, .SizeBytes = size, .IsTarget = False,
                                  .ExcludeReason = $"対象拡張子外({If(String.IsNullOrEmpty(ext), "拡張子なし", ext.ToLowerInvariant())})"})
                          End If
                      End Sub
        For Each item In items
            If Directory.Exists(item) Then
                Dim opt = If(includeSubfolders, SearchOption.AllDirectories, SearchOption.TopDirectoryOnly)
                Dim found As New List(Of String)()
                Try
                    found.AddRange(Directory.EnumerateFiles(item, "*", opt))
                Catch ex As UnauthorizedAccessException
                Catch ex As IOException
                End Try
                found.Sort(StringComparer.OrdinalIgnoreCase)
                For Each f In found
                    addFile(f)
                Next
            ElseIf File.Exists(item) Then
                addFile(item)
            ElseIf seenExcluded.Add(item) Then
                summary.ExcludedFiles.Add(New DryRunFileItem With {
                    .FilePath = item, .SizeBytes = 0, .IsTarget = False,
                    .ExcludeReason = "ファイル・フォルダが存在しない"})
            End If
        Next
        summary.TargetFiles.Sort(Function(a, b) String.Compare(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase))
        Return summary
    End Function

    Public Function QuoteArgument(value As String) As String
        Return Chr(34) & value.Replace(Chr(34), "\" & Chr(34)) & Chr(34)
    End Function

    Public Function BuildArguments(files As IEnumerable(Of String)) As String
        Return String.Join(" ", files.Select(Function(f) QuoteArgument(f)))
    End Function

    ' 引数文字列が上限未満になる単位へ分割する。単体で上限を超えるファイルは単独チャンクにする。
    Public Function SplitByArgumentLength(files As IEnumerable(Of String),
                                          Optional maxLength As Integer = DefaultMaxArgumentLength) As List(Of List(Of String))
        If maxLength <= 0 Then Throw New ArgumentOutOfRangeException(NameOf(maxLength))
        Dim chunks As New List(Of List(Of String))()
        Dim current As New List(Of String)()
        Dim currentLength = 0
        For Each f In files
            Dim quotedLength = QuoteArgument(f).Length
            Dim addedLength = If(current.Count = 0, quotedLength, quotedLength + 1)
            If current.Count > 0 AndAlso currentLength + addedLength > maxLength Then
                chunks.Add(current)
                current = New List(Of String)()
                currentLength = 0
                addedLength = quotedLength
            End If
            current.Add(f)
            currentLength += addedLength
        Next
        If current.Count > 0 Then chunks.Add(current)
        Return chunks
    End Function
End Module

Public Class PresetStore
    Private ReadOnly _filePath As String
    Public Property Presets As New List(Of JobPreset)()

    Public Sub New(filePath As String)
        _filePath = filePath
        Load()
    End Sub

    Public Sub Load()
        Presets = New List(Of JobPreset)()
        If Not File.Exists(_filePath) Then Return
        Try
            Dim loaded = JsonSerializer.Deserialize(Of List(Of JobPreset))(File.ReadAllText(_filePath))
            If loaded IsNot Nothing Then Presets = loaded
        Catch ex As Exception
            Presets = New List(Of JobPreset)()
        End Try
    End Sub

    Public Sub Save()
        Dim dir = Path.GetDirectoryName(_filePath)
        If Not String.IsNullOrEmpty(dir) Then Directory.CreateDirectory(dir)
        File.WriteAllText(_filePath, JsonSerializer.Serialize(Presets,
            New JsonSerializerOptions With {.WriteIndented = True}))
    End Sub

    Public Sub Upsert(preset As JobPreset)
        Dim existing = Presets.FirstOrDefault(
            Function(p) String.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase))
        If existing Is Nothing Then
            Presets.Add(preset)
        Else
            existing.DropletPath = preset.DropletPath
            existing.InputFolder = preset.InputFolder
            existing.Extensions = preset.Extensions
            existing.IncludeSubfolders = preset.IncludeSubfolders
        End If
        Save()
    End Sub

    Public Function Remove(name As String) As Boolean
        Dim existing = Presets.FirstOrDefault(
            Function(p) String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        If existing Is Nothing Then Return False
        Presets.Remove(existing)
        Save()
        Return True
    End Function

    Public Function Find(name As String) As JobPreset
        Return Presets.FirstOrDefault(
            Function(p) String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
    End Function
End Class

Public Class CompletionStore
    Private ReadOnly _filePath As String
    Public Property Records As New List(Of CompletionRecord)()

    Public Sub New(filePath As String)
        _filePath = filePath
        Load()
    End Sub

    Public Sub Load()
        Records = New List(Of CompletionRecord)()
        If Not File.Exists(_filePath) Then Return
        Try
            Dim loaded = JsonSerializer.Deserialize(Of List(Of CompletionRecord))(File.ReadAllText(_filePath))
            If loaded IsNot Nothing Then Records = loaded
        Catch ex As Exception
            Records = New List(Of CompletionRecord)()
        End Try
    End Sub

    Public Sub Save()
        Dim dir = Path.GetDirectoryName(_filePath)
        If Not String.IsNullOrEmpty(dir) Then Directory.CreateDirectory(dir)
        File.WriteAllText(_filePath, JsonSerializer.Serialize(Records,
            New JsonSerializerOptions With {.WriteIndented = True}))
    End Sub

    ' 同じドロップレット・同じフォルダ・同じ対象件数なら完了済みとみなす。
    ' 件数が変わっていれば新規ファイル追加と判断して再処理対象にする。
    Public Function IsCompleted(dropletPath As String, folderPath As String, fileCount As Integer) As Boolean
        Return Records.Any(Function(r) String.Equals(r.DropletPath, dropletPath, StringComparison.OrdinalIgnoreCase) AndAlso
                                       String.Equals(r.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase) AndAlso
                                       r.FileCount = fileCount)
    End Function

    Public Sub MarkCompleted(dropletPath As String, folderPath As String, fileCount As Integer,
                             Optional completedAt As DateTime? = Nothing)
        Dim existing = Records.FirstOrDefault(
            Function(r) String.Equals(r.DropletPath, dropletPath, StringComparison.OrdinalIgnoreCase) AndAlso
                        String.Equals(r.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
        If existing Is Nothing Then
            Records.Add(New CompletionRecord With {
                .DropletPath = dropletPath, .FolderPath = folderPath,
                .FileCount = fileCount, .CompletedAt = If(completedAt, DateTime.Now)})
        Else
            existing.FileCount = fileCount
            existing.CompletedAt = If(completedAt, DateTime.Now)
        End If
        Save()
    End Sub
End Class

' コピー完了待ち判定: 同じスナップショット(件数・合計サイズ・最新更新時刻)が
' 必要回数続いたら安定したとみなす。
Public Class StabilityChecker
    Private ReadOnly _requiredStableCount As Integer
    Private _lastSignature As String = Nothing
    Private _stableCount As Integer = 0

    Public Sub New(Optional requiredStableCount As Integer = 2)
        _requiredStableCount = Math.Max(1, requiredStableCount)
    End Sub

    Public Function Observe(signature As String) As Boolean
        If signature Is Nothing OrElse signature = "" Then
            _lastSignature = Nothing
            _stableCount = 0
            Return False
        End If
        If signature = _lastSignature Then
            _stableCount += 1
        Else
            _lastSignature = signature
            _stableCount = 1
        End If
        Return _stableCount >= _requiredStableCount
    End Function

    Public Sub Reset()
        _lastSignature = Nothing
        _stableCount = 0
    End Sub

    Public Shared Function FolderSignature(folder As String, extensions As IEnumerable(Of String)) As String
        Dim files = DropletJobLogic.CollectFiles(folder, extensions, True)
        If files.Count = 0 Then Return ""
        Dim totalSize As Long = 0
        Dim latest As DateTime = DateTime.MinValue
        For Each f In files
            Try
                Dim info As New FileInfo(f)
                totalSize += info.Length
                If info.LastWriteTimeUtc > latest Then latest = info.LastWriteTimeUtc
            Catch ex As IOException
                Return ""
            End Try
        Next
        Return $"{files.Count}|{totalSize}|{latest.Ticks}"
    End Function

    ' 全ファイルが共有読み取りで開けるか(コピー中ロックの検知)
    Public Shared Function CanOpenAll(folder As String, extensions As IEnumerable(Of String)) As Boolean
        For Each f In DropletJobLogic.CollectFiles(folder, extensions, True)
            Try
                Using fs = New FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                End Using
            Catch ex As IOException
                Return False
            Catch ex As UnauthorizedAccessException
                Return False
            End Try
        Next
        Return True
    End Function
End Class

' 直列実行キュー(重複投入の除去付き)
Public Class FolderJobQueue
    Private ReadOnly _queue As New Queue(Of FolderJob)()
    Private ReadOnly _keys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    Private Shared Function KeyOf(job As FolderJob) As String
        Return job.DropletPath & "|" & job.FolderPath
    End Function

    Public Function Enqueue(job As FolderJob) As Boolean
        If Not _keys.Add(KeyOf(job)) Then Return False
        _queue.Enqueue(job)
        Return True
    End Function

    Public Function TryDequeue(ByRef job As FolderJob) As Boolean
        If _queue.Count = 0 Then
            job = Nothing
            Return False
        End If
        job = _queue.Dequeue()
        _keys.Remove(KeyOf(job))
        Return True
    End Function

    Public ReadOnly Property Count As Integer
        Get
            Return _queue.Count
        End Get
    End Property
End Class

' タイムアウトなどで保留したフォルダを保持する。
Public Class HeldFolderJob
    Public Property DropletPath As String = ""
    Public Property FolderPath As String = ""
    Public Property FileCount As Integer
    Public Property HeldAt As DateTime
    Public Property Reason As String = ""
End Class

Public Class HeldFolderJobs
    Private ReadOnly _items As New List(Of HeldFolderJob)()
    Private ReadOnly _keys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    Public Sub Add(job As FolderJob, reason As String, heldAt As DateTime)
        If Not _keys.Add(job.DropletPath & "|" & job.FolderPath) Then Return
        _items.Add(New HeldFolderJob With {
            .DropletPath = job.DropletPath, .FolderPath = job.FolderPath,
            .FileCount = job.Files.Count, .HeldAt = heldAt, .Reason = reason})
    End Sub

    Public ReadOnly Property Items As IReadOnlyList(Of HeldFolderJob)
        Get
            Return _items.AsReadOnly()
        End Get
    End Property

    Public ReadOnly Property Count As Integer
        Get
            Return _items.Count
        End Get
    End Property

    Public Function FormatSummary() As String
        Return String.Join(Environment.NewLine, _items.Select(Function(item) $"保留中: {item.FolderPath} ({item.FileCount}件) - {item.Reason}"))
    End Function
End Class
