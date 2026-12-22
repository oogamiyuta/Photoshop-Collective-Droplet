Imports System.IO
Imports System.Text.Json

' ドロップレットとフォルダの対応プロファイル (Hub 489)
' 仕様 (決定的にテストできる範囲に限定する):
' - 現在の設定保存形式は settings.csv (ドロップレット一覧) と job-presets.json (JobPreset) で、
'   PC移行には使えないため、対応表だけを1つのJSONファイルへ書き出す/読み込む。
' - プロファイル形式: {"Version":1,"ExportedAt":...,"Mappings":[{"FolderPath":...,"DropletPath":...}]}
' - 読み込み時の検証: フォルダ空欄・ドロップレット空欄・.exeでないドロップレットは不正行として除外し警告する。
'   同じフォルダの重複は先勝ちとし、後の行は警告して除外する。
' - GUIからは独立しており、このファイルだけで単体検証できる (MappingProfileSelfTest)。

Public Class DropletFolderMapping
    Public Property FolderPath As String = ""
    Public Property DropletPath As String = ""
End Class

Public Class MappingProfile
    Public Property Version As Integer = 1
    Public Property ExportedAt As DateTime
    Public Property Mappings As New List(Of DropletFolderMapping)()
End Class

Public Class MappingProfileValidation
    Public Property Mappings As New List(Of DropletFolderMapping)()
    Public Property Warnings As New List(Of String)()
    Public ReadOnly Property ValidCount As Integer
        Get
            Return Mappings.Count
        End Get
    End Property
    Public Function SummaryText() As String
        Return $"有効 {ValidCount} 件 / 警告 {Warnings.Count} 件"
    End Function
End Class

Public Module MappingProfileLogic
    Public Const CurrentVersion As Integer = 1

    Public Function BuildMappingsFromPresets(presets As IEnumerable(Of JobPreset)) As List(Of DropletFolderMapping)
        Dim result As New List(Of DropletFolderMapping)()
        If presets Is Nothing Then Return result
        For Each p In presets
            If p Is Nothing Then Continue For
            If String.IsNullOrWhiteSpace(p.InputFolder) OrElse String.IsNullOrWhiteSpace(p.DropletPath) Then Continue For
            result.Add(New DropletFolderMapping With {.FolderPath = p.InputFolder.Trim(), .DropletPath = p.DropletPath.Trim()})
        Next
        Return result
    End Function

    Public Function SerializeProfile(mappings As IEnumerable(Of DropletFolderMapping),
                                     Optional exportedAt As DateTime? = Nothing) As String
        Dim profile As New MappingProfile With {
            .Version = CurrentVersion,
            .ExportedAt = If(exportedAt, DateTime.Now),
            .Mappings = If(mappings, Enumerable.Empty(Of DropletFolderMapping)()).ToList()}
        Return JsonSerializer.Serialize(profile, New JsonSerializerOptions With {.WriteIndented = True})
    End Function

    Public Function ValidateAndParse(text As String) As MappingProfileValidation
        Dim result As New MappingProfileValidation()
        If String.IsNullOrWhiteSpace(text) Then
            result.Warnings.Add("プロファイルが空です")
            Return result
        End If
        Dim profile As MappingProfile = Nothing
        Try
            profile = JsonSerializer.Deserialize(Of MappingProfile)(text)
        Catch ex As Exception
            result.Warnings.Add("JSONとして読み取れませんでした: " & ex.Message)
            Return result
        End Try
        If profile Is Nothing OrElse profile.Mappings Is Nothing Then
            result.Warnings.Add("対応表(Mappings)がありません")
            Return result
        End If
        If profile.Version <> CurrentVersion Then
            result.Warnings.Add($"バージョンが想定と異なります(ファイル: {profile.Version} / 対応: {CurrentVersion})。読み取れる範囲で検証します")
        End If
        Dim seenFolders As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For i As Integer = 0 To profile.Mappings.Count - 1
            Dim m = profile.Mappings(i)
            Dim row = i + 1
            If m Is Nothing OrElse String.IsNullOrWhiteSpace(m.FolderPath) Then
                result.Warnings.Add($"{row}行目: フォルダが空欄のため除外しました")
                Continue For
            End If
            If String.IsNullOrWhiteSpace(m.DropletPath) Then
                result.Warnings.Add($"{row}行目: ドロップレットが空欄のため除外しました ({m.FolderPath})")
                Continue For
            End If
            If Not m.DropletPath.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase) Then
                result.Warnings.Add($"{row}行目: ドロップレットが.exeではありません ({m.DropletPath})")
                Continue For
            End If
            If Not seenFolders.Add(m.FolderPath.Trim()) Then
                result.Warnings.Add($"{row}行目: フォルダが重複しているため除外しました ({m.FolderPath})")
                Continue For
            End If
            result.Mappings.Add(New DropletFolderMapping With {
                .FolderPath = m.FolderPath.Trim(), .DropletPath = m.DropletPath.Trim()})
        Next
        Return result
    End Function

    Public Sub ExportToFile(path As String, mappings As IEnumerable(Of DropletFolderMapping))
        Dim dir = IO.Path.GetDirectoryName(path)
        If Not String.IsNullOrEmpty(dir) Then Directory.CreateDirectory(dir)
        File.WriteAllText(path, SerializeProfile(mappings))
    End Sub

    Public Function ImportFromFile(path As String) As MappingProfileValidation
        If Not File.Exists(path) Then
            Dim missing As New MappingProfileValidation()
            missing.Warnings.Add("ファイルが存在しません: " & path)
            Return missing
        End If
        Return ValidateAndParse(File.ReadAllText(path))
    End Function
End Module

Public Module MappingProfileSelfTest
    ' SelfTest.RunAll から呼ばれる。失敗したテスト名のリストを返す (空なら全件合格)。
    Public Function RunAll() As List(Of String)
        Dim failures As New List(Of String)()
        Dim check As Action(Of Boolean, String) =
            Sub(ok As Boolean, name As String)
                If Not ok Then failures.Add(name)
            End Sub
        Try
            Dim mappings As New List(Of DropletFolderMapping) From {
                New DropletFolderMapping With {.FolderPath = "C:\work\resize", .DropletPath = "C:\drops\resize.exe"},
                New DropletFolderMapping With {.FolderPath = "C:\work\color", .DropletPath = "C:\drops\color.exe"}}
            Dim text = MappingProfileLogic.SerializeProfile(mappings, New DateTime(2026, 12, 22, 12, 0, 0))
            Dim parsed = MappingProfileLogic.ValidateAndParse(text)
            check(parsed.ValidCount = 2 AndAlso parsed.Warnings.Count = 0, "profile roundtrip")
            check(parsed.Mappings(0).FolderPath = "C:\work\resize", "profile first row kept")

            Dim presets As New List(Of JobPreset) From {
                New JobPreset With {.Name = "a", .DropletPath = "x.exe", .InputFolder = "C:\in"},
                New JobPreset With {.Name = "b", .DropletPath = "y.exe", .InputFolder = ""}}
            check(MappingProfileLogic.BuildMappingsFromPresets(presets).Count = 1, "profile from presets skips empty folder")

            Dim badText = "{""Version"":1,""Mappings"":[" &
                "{""FolderPath"":"""",""DropletPath"":""a.exe""}," &
                "{""FolderPath"":""C:\\a"",""DropletPath"":""""}," &
                "{""FolderPath"":""C:\\b"",""DropletPath"":""b.txt""}," &
                "{""FolderPath"":""C:\\c"",""DropletPath"":""c.exe""}," &
                "{""FolderPath"":""c:\\C"",""DropletPath"":""d.exe""}]}"
            Dim bad = MappingProfileLogic.ValidateAndParse(badText)
            check(bad.ValidCount = 1 AndAlso bad.Warnings.Count = 4, "profile invalid rows warned and excluded")
            check(bad.SummaryText().Contains("有効 1 件"), "profile summary text")
            check(MappingProfileLogic.ValidateAndParse("not json").Warnings.Count = 1, "profile broken json warned")
            check(MappingProfileLogic.ValidateAndParse("").Warnings.Count = 1, "profile empty warned")

            Dim tmp = IO.Path.Combine(IO.Path.GetTempPath(), "pcd-profile-selftest-" & Guid.NewGuid().ToString("N") & ".json")
            MappingProfileLogic.ExportToFile(tmp, mappings)
            Dim fromFile = MappingProfileLogic.ImportFromFile(tmp)
            check(fromFile.ValidCount = 2, "profile file roundtrip")
            File.Delete(tmp)
            check(MappingProfileLogic.ImportFromFile(tmp).Warnings.Count = 1, "profile missing file warned")
        Catch ex As Exception
            failures.Add("profile exception: " & ex.Message)
        End Try
        Return failures
    End Function
End Module
