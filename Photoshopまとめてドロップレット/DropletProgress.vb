Imports System.IO
Imports System.Text

' ドロップレット実行の進捗判定(ハブtask313)。
' 処理前後のスナップショット差分でファイル単位の状態を判定する。
' 完了 = 処理後にファイルが新規作成または変化した、失敗 = 実行側が失敗として記録した、
' 未処理 = 処理前後で変化が確認できない。失敗と未処理だけを再実行リストへ残す。
Public Enum FileProgressStatus
    Completed
    Failed
    Unprocessed
End Enum

Public Class FileSnapshotEntry
    Public Property FilePath As String = ""
    Public Property SizeBytes As Long
    Public Property LastWriteUtcTicks As Long

    Public Function SameContentAs(other As FileSnapshotEntry) As Boolean
        If other Is Nothing Then Return False
        Return SizeBytes = other.SizeBytes AndAlso LastWriteUtcTicks = other.LastWriteUtcTicks
    End Function
End Class

Public Class FileProgressItem
    Public Property FilePath As String = ""
    Public Property Status As FileProgressStatus
    Public Property Reason As String = ""
End Class

Public Class FolderProgress
    Public Property FolderPath As String = ""
    Public Property Total As Integer
    Public Property Completed As Integer
    Public Property Failed As Integer
    Public Property Unprocessed As Integer
    Public ReadOnly Property ProgressRate As Double
        Get
            If Total = 0 Then Return 0
            Return Completed / Total
        End Get
    End Property
End Class

Public Class ProgressReport
    Public Property Items As New List(Of FileProgressItem)()
    Public Property Folders As New List(Of FolderProgress)()
    Public ReadOnly Property Total As Integer
        Get
            Return Items.Count
        End Get
    End Property
    Public ReadOnly Property CompletedCount As Integer
        Get
            Return Items.Where(Function(i) i.Status = FileProgressStatus.Completed).Count()
        End Get
    End Property
    Public ReadOnly Property FailedCount As Integer
        Get
            Return Items.Where(Function(i) i.Status = FileProgressStatus.Failed).Count()
        End Get
    End Property
    Public ReadOnly Property UnprocessedCount As Integer
        Get
            Return Items.Where(Function(i) i.Status = FileProgressStatus.Unprocessed).Count()
        End Get
    End Property
    Public ReadOnly Property ProgressRate As Double
        Get
            If Total = 0 Then Return 0
            Return CompletedCount / Total
        End Get
    End Property
End Class

Public Module DropletProgressLogic
    Public Function StatusText(status As FileProgressStatus) As String
        Select Case status
            Case FileProgressStatus.Completed
                Return "完了"
            Case FileProgressStatus.Failed
                Return "失敗"
            Case Else
                Return "未処理"
        End Select
    End Function

    ' 対象ファイル群のスナップショット(存在しないファイルは含めない)
    Public Function TakeSnapshot(files As IEnumerable(Of String)) As Dictionary(Of String, FileSnapshotEntry)
        Dim result As New Dictionary(Of String, FileSnapshotEntry)(StringComparer.OrdinalIgnoreCase)
        For Each f In files
            If result.ContainsKey(f) Then Continue For
            Try
                Dim info As New FileInfo(f)
                If Not info.Exists Then Continue For
                result(f) = New FileSnapshotEntry With {
                    .FilePath = f, .SizeBytes = info.Length, .LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks}
            Catch ex As IOException
            Catch ex As UnauthorizedAccessException
            End Try
        Next
        Return result
    End Function

    ' フォルダ配下(対象拡張子)のスナップショット
    Public Function TakeFolderSnapshot(folder As String, extensions As IEnumerable(Of String),
                                       includeSubfolders As Boolean) As Dictionary(Of String, FileSnapshotEntry)
        Return TakeSnapshot(DropletJobLogic.CollectFiles(folder, extensions, includeSubfolders))
    End Function

    ' 処理前後の差分と失敗記録からファイル単位の進捗レポートを作る。
    ' 失敗記録が最優先(出力があっても実行側の失敗を失敗として残す)。
    Public Function BuildReport(inputFiles As IEnumerable(Of String),
                                before As IDictionary(Of String, FileSnapshotEntry),
                                after As IDictionary(Of String, FileSnapshotEntry),
                                failedFiles As IEnumerable(Of String)) As ProgressReport
        Dim failedSet As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If failedFiles IsNot Nothing Then
            For Each f In failedFiles
                failedSet.Add(f)
            Next
        End If
        Dim report As New ProgressReport()
        Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For Each f In inputFiles
            If Not seen.Add(f) Then Continue For
            Dim item As New FileProgressItem With {.FilePath = f}
            Dim afterEntry As FileSnapshotEntry = Nothing
            Dim beforeEntry As FileSnapshotEntry = Nothing
            If after IsNot Nothing Then after.TryGetValue(f, afterEntry)
            If before IsNot Nothing Then before.TryGetValue(f, beforeEntry)
            If failedSet.Contains(f) Then
                item.Status = FileProgressStatus.Failed
                item.Reason = "ドロップレット実行が失敗した"
            ElseIf afterEntry IsNot Nothing AndAlso Not afterEntry.SameContentAs(beforeEntry) Then
                item.Status = FileProgressStatus.Completed
                item.Reason = ""
            ElseIf afterEntry Is Nothing Then
                item.Status = FileProgressStatus.Unprocessed
                item.Reason = "処理後のファイルが確認できない"
            Else
                item.Status = FileProgressStatus.Unprocessed
                item.Reason = "処理前後で変化が確認できない"
            End If
            report.Items.Add(item)
        Next
        report.Items.Sort(Function(a, b) String.Compare(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase))
        Dim groups As New Dictionary(Of String, FolderProgress)(StringComparer.OrdinalIgnoreCase)
        For Each item In report.Items
            Dim folder = Path.GetDirectoryName(item.FilePath)
            If String.IsNullOrEmpty(folder) Then folder = item.FilePath
            Dim fp As FolderProgress = Nothing
            If Not groups.TryGetValue(folder, fp) Then
                fp = New FolderProgress With {.FolderPath = folder}
                groups(folder) = fp
            End If
            fp.Total += 1
            Select Case item.Status
                Case FileProgressStatus.Completed
                    fp.Completed += 1
                Case FileProgressStatus.Failed
                    fp.Failed += 1
                Case Else
                    fp.Unprocessed += 1
            End Select
        Next
        report.Folders = groups.Values.ToList()
        report.Folders.Sort(Function(a, b) String.Compare(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase))
        Return report
    End Function

    ' 再実行リスト: 失敗と未処理だけ(完了は含めない)
    Public Function BuildRetryList(report As ProgressReport) As List(Of String)
        Dim result As New List(Of String)()
        For Each item In report.Items
            If item.Status <> FileProgressStatus.Completed Then result.Add(item.FilePath)
        Next
        Return result
    End Function

    Public Function CsvEscape(value As String) As String
        If value Is Nothing Then Return ""
        If value.Contains(","c) OrElse value.Contains(""""c) OrElse value.Contains(vbCr) OrElse value.Contains(vbLf) Then
            Return """" & value.Replace("""", """""") & """"
        End If
        Return value
    End Function

    ' 進捗CSV。onlyRetry=True で再実行リスト(失敗+未処理だけ)になる。
    Public Function BuildProgressCsv(report As ProgressReport, onlyRetry As Boolean) As String
        Dim sb As New StringBuilder()
        sb.AppendLine("ファイル,フォルダ,状態,理由")
        For Each item In report.Items
            If onlyRetry AndAlso item.Status = FileProgressStatus.Completed Then Continue For
            Dim folder = Path.GetDirectoryName(item.FilePath)
            sb.AppendLine(String.Join(",", {
                CsvEscape(item.FilePath), CsvEscape(If(folder, "")), CsvEscape(StatusText(item.Status)), CsvEscape(item.Reason)}))
        Next
        Return sb.ToString()
    End Function
End Module
