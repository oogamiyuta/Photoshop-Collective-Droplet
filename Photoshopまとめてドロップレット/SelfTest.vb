Imports System.IO

' --selftest で実行する自己検証。実ドロップレット・実Photoshopは使わない。
Public Module SelfTest
    Private _passed As Integer
    Private _failed As Integer
    Private ReadOnly _log As New List(Of String)()

    Private Sub Check(name As String, condition As Boolean)
        If condition Then
            _passed += 1
            _log.Add($"PASS {name}")
        Else
            _failed += 1
            _log.Add($"FAIL {name}")
        End If
    End Sub

    Public Function Run(outputPath As String) As Integer
        _passed = 0
        _failed = 0
        _log.Clear()
        Dim root = Path.Combine(Path.GetTempPath(), "pcd-selftest-" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root)
        Try
            RunAll(root)
        Catch ex As Exception
            Check("例外なし: " & ex.Message, False)
        Finally
            Try
                Directory.Delete(root, True)
            Catch ex As IOException
            End Try
        End Try
        _log.Add($"selftest {_passed}/{_passed + _failed}")
        If Not String.IsNullOrEmpty(outputPath) Then
            File.WriteAllLines(outputPath, _log)
        End If
        Return If(_failed = 0, 0, 1)
    End Function

    Private Sub RunAll(root As String)
        ' 拡張子正規化
        Dim exts = DropletJobLogic.NormalizeExtensions("png;.JPG, jpeg;.png")
        Check("拡張子正規化・重複除去", exts.Count = 3 AndAlso exts(0) = ".png" AndAlso exts(1) = ".jpg")
        Check("拡張子空は空リスト", DropletJobLogic.NormalizeExtensions("").Count = 0)
        Check("対象判定", DropletJobLogic.IsTargetFile("a.PNG", exts))
        Check("非対象判定", Not DropletJobLogic.IsTargetFile("a.txt", exts))

        ' ファイル収集
        Dim inDir = Path.Combine(root, "input")
        Dim subDir = Path.Combine(inDir, "sub")
        Directory.CreateDirectory(subDir)
        File.WriteAllText(Path.Combine(inDir, "a.png"), "1")
        File.WriteAllText(Path.Combine(inDir, "b.txt"), "2")
        File.WriteAllText(Path.Combine(subDir, "c.jpg"), "333")
        Dim all = DropletJobLogic.CollectFiles(inDir, exts, True)
        Check("再帰収集", all.Count = 2)
        Check("非再帰収集", DropletJobLogic.CollectFiles(inDir, exts, False).Count = 1)
        Check("存在しないフォルダは空", DropletJobLogic.CollectFiles(Path.Combine(root, "none"), exts, True).Count = 0)

        ' フォルダ単位ジョブ化
        Dim jobs = DropletJobLogic.BuildFolderJobs("drop.exe", {inDir}, exts, True)
        Check("フォルダ別ジョブ数", jobs.Count = 2)
        Check("ジョブ内ファイル数", jobs.Sum(Function(j) j.Files.Count) = 2)
        Dim fileJobs = DropletJobLogic.BuildFolderJobs("drop.exe",
            {Path.Combine(inDir, "a.png"), Path.Combine(inDir, "a.png"), Path.Combine(inDir, "b.txt")}, exts, True)
        Check("ファイル重複除去と非対象除外", fileJobs.Count = 1 AndAlso fileJobs(0).Files.Count = 1)

        ' 引数分割
        Dim many = Enumerable.Range(1, 100).Select(Function(i) $"C:\images\folder {i}\file{i}.png").ToList()
        Dim chunks = DropletJobLogic.SplitByArgumentLength(many, 200)
        Check("分割で全件保持", chunks.Sum(Function(c) c.Count) = 100)
        Check("各チャンク引数長が上限以下",
              chunks.All(Function(c) DropletJobLogic.BuildArguments(c).Length <= 200))
        Check("分割が発生する", chunks.Count > 1)
        Dim singleLong = DropletJobLogic.SplitByArgumentLength({New String("x"c, 500) & ".png"}, 100)
        Check("単体超過は単独チャンク", singleLong.Count = 1 AndAlso singleLong(0).Count = 1)
        Check("空入力は空チャンク", DropletJobLogic.SplitByArgumentLength(New List(Of String)()).Count = 0)
        Check("空白入りパスの引用", DropletJobLogic.QuoteArgument("C:\a b\c.png") = """C:\a b\c.png""")
        Check("引数結合", DropletJobLogic.BuildArguments({"a.png", "b.png"}) = """a.png"" ""b.png""")

        ' プリセット保存・切替
        Dim presetFile = Path.Combine(root, "presets.json")
        Dim store As New PresetStore(presetFile)
        store.Upsert(New JobPreset With {.Name = "リサイズ", .DropletPath = "resize.exe",
                     .InputFolder = inDir, .Extensions = ".png;.jpg", .IncludeSubfolders = True})
        store.Upsert(New JobPreset With {.Name = "色変換", .DropletPath = "color.exe",
                     .InputFolder = subDir, .Extensions = ".tiff", .IncludeSubfolders = False})
        Dim reloaded As New PresetStore(presetFile)
        Check("プリセット再読込", reloaded.Presets.Count = 2)
        Check("プリセット検索", reloaded.Find("色変換") IsNot Nothing AndAlso
              reloaded.Find("色変換").DropletPath = "color.exe" AndAlso
              Not reloaded.Find("色変換").IncludeSubfolders)
        store.Upsert(New JobPreset With {.Name = "リサイズ", .DropletPath = "resize2.exe",
                     .InputFolder = subDir, .Extensions = ".png", .IncludeSubfolders = False})
        Check("同名プリセット上書き", store.Presets.Count = 2 AndAlso store.Find("リサイズ").DropletPath = "resize2.exe")
        Check("プリセット削除", store.Remove("色変換") AndAlso store.Presets.Count = 1)
        Check("無いプリセット削除はFalse", Not store.Remove("無い"))

        ' 完了記録・途中再開
        Dim completionFile = Path.Combine(root, "completion.json")
        Dim completion As New CompletionStore(completionFile)
        Check("未完了はFalse", Not completion.IsCompleted("drop.exe", inDir, 2))
        completion.MarkCompleted("drop.exe", inDir, 2, New DateTime(2026, 12, 16, 12, 0, 0))
        Check("完了済み判定", completion.IsCompleted("drop.exe", inDir, 2))
        Check("件数変化は再処理対象", Not completion.IsCompleted("drop.exe", inDir, 3))
        Check("別ドロップレットは再処理対象", Not completion.IsCompleted("other.exe", inDir, 2))
        Dim completion2 As New CompletionStore(completionFile)
        Check("完了記録の永続化", completion2.IsCompleted("drop.exe", inDir, 2) AndAlso
              completion2.Records(0).CompletedAt = New DateTime(2026, 12, 16, 12, 0, 0))
        completion.MarkCompleted("drop.exe", inDir, 3)
        Check("完了記録の更新", completion.Records.Count = 1 AndAlso completion.IsCompleted("drop.exe", inDir, 3))

        ' コピー完了待ち(安定判定)
        Dim checker As New StabilityChecker(2)
        Check("初回観測は未安定", Not checker.Observe("2|100|1"))
        Check("同署名2回で安定", checker.Observe("2|100|1"))
        Dim checker2 As New StabilityChecker(2)
        checker2.Observe("2|100|1")
        Check("署名変化でリセット", Not checker2.Observe("3|150|2"))
        Check("空署名は未安定", Not checker2.Observe(""))
        Dim sig1 = StabilityChecker.FolderSignature(inDir, exts)
        Check("フォルダ署名生成", sig1.StartsWith("2|"))
        File.AppendAllText(Path.Combine(inDir, "a.png"), "more")
        Check("サイズ変化で署名変化", StabilityChecker.FolderSignature(inDir, exts) <> sig1)
        Check("開けるファイル判定", StabilityChecker.CanOpenAll(inDir, exts))

        ' ドライラン(297): 実行せず対象・対象外と理由を列挙する
        Dim dry = DropletJobLogic.BuildDryRun({inDir}, exts, True)
        Check("ドライラン対象件数", dry.TargetCount = 2)
        Check("ドライラン対象外件数", dry.ExcludedCount = 1 AndAlso dry.ExcludedFiles(0).FilePath.EndsWith("b.txt"))
        Check("ドライラン除外理由は拡張子外", dry.ExcludedFiles(0).ExcludeReason.Contains("対象拡張子外"))
        Check("ドライラン合計容量", dry.TotalSizeBytes = 5 + 3)
        Dim dryMissing = DropletJobLogic.BuildDryRun({Path.Combine(root, "missing.png")}, exts, True)
        Check("ドライラン存在しない項目は対象外", dryMissing.TargetCount = 0 AndAlso dryMissing.ExcludedCount = 1 AndAlso
              dryMissing.ExcludedFiles(0).ExcludeReason.Contains("存在しない"))
        Dim dryDup = DropletJobLogic.BuildDryRun({Path.Combine(inDir, "a.png"), Path.Combine(inDir, "a.png")}, exts, True)
        Check("ドライラン重複除去", dryDup.TargetCount = 1)
        Dim dryOverlap = DropletJobLogic.BuildDryRun({inDir, inDir}, exts, True)
        Check("ドライラン対象外も重複除去", dryOverlap.TargetCount = 2 AndAlso dryOverlap.ExcludedCount = 1)

        ' 進捗判定(313): 処理前後スナップショットの差分で完了/失敗/未処理を判定する
        Dim progDir = Path.Combine(root, "progress")
        Directory.CreateDirectory(progDir)
        Dim px = Path.Combine(progDir, "x.png")
        Dim py = Path.Combine(progDir, "y.png")
        Dim pz = Path.Combine(progDir, "z.png")
        Dim pw = Path.Combine(progDir, "w.png")
        File.WriteAllText(px, "1")
        File.WriteAllText(py, "22")
        File.WriteAllText(pz, "333")
        Dim snapBefore = DropletProgressLogic.TakeSnapshot({px, py, pz, pw})
        Check("スナップショットは存在分のみ", snapBefore.Count = 3)
        File.AppendAllText(px, "changed")
        File.WriteAllText(pw, "new")
        Dim snapAfter = DropletProgressLogic.TakeSnapshot({px, py, pz, pw})
        Dim report = DropletProgressLogic.BuildReport({px, py, pz, pw}, snapBefore, snapAfter, {pz})
        Dim byName = report.Items.ToDictionary(Function(i) Path.GetFileName(i.FilePath))
        Check("変化したファイルは完了", byName("x.png").Status = FileProgressStatus.Completed)
        Check("新規作成は完了", byName("w.png").Status = FileProgressStatus.Completed)
        Check("変化なしは未処理", byName("y.png").Status = FileProgressStatus.Unprocessed)
        Check("失敗記録は失敗", byName("z.png").Status = FileProgressStatus.Failed)
        Check("進捗集計", report.Total = 4 AndAlso report.CompletedCount = 2 AndAlso
              report.FailedCount = 1 AndAlso report.UnprocessedCount = 1 AndAlso
              Math.Abs(report.ProgressRate - 0.5) < 0.0001)
        Check("フォルダ別集計", report.Folders.Count = 1 AndAlso report.Folders(0).Total = 4 AndAlso
              report.Folders(0).Completed = 2)
        Dim retry = DropletProgressLogic.BuildRetryList(report)
        Check("再実行リストは失敗と未処理だけ", retry.Count = 2 AndAlso retry.Contains(py) AndAlso retry.Contains(pz))
        Dim retryCsv = DropletProgressLogic.BuildProgressCsv(report, True)
        Check("再実行CSVに完了を含まない", retryCsv.Contains("ファイル,フォルダ,状態,理由") AndAlso
              Not retryCsv.Contains("x.png") AndAlso retryCsv.Contains("z.png") AndAlso retryCsv.Contains("失敗"))
        Dim allCsv = DropletProgressLogic.BuildProgressCsv(report, False)
        Check("進捗CSVは全件含む", allCsv.Contains("x.png") AndAlso allCsv.Contains("完了"))
        Check("CSVエスケープ", DropletProgressLogic.CsvEscape("a,""b""") = Chr(34) & "a," & Chr(34) & Chr(34) & "b" & Chr(34) & Chr(34) & Chr(34))
        Check("フォルダスナップショット", DropletProgressLogic.TakeFolderSnapshot(progDir, exts, False).Count = 4)
        Dim emptyReport = DropletProgressLogic.BuildReport(New List(Of String)(), snapBefore, snapAfter, Nothing)
        Check("空入力の進捗率は0", emptyReport.Total = 0 AndAlso emptyReport.ProgressRate = 0)

        ' 直列キュー重複除去
        Dim queue As New FolderJobQueue()
        Dim job1 As New FolderJob With {.DropletPath = "drop.exe", .FolderPath = inDir}
        Check("キュー投入", queue.Enqueue(job1))
        Check("同一ジョブ重複投入を拒否", Not queue.Enqueue(
              New FolderJob With {.DropletPath = "drop.exe", .FolderPath = inDir}))
        Check("別フォルダは投入可", queue.Enqueue(
              New FolderJob With {.DropletPath = "drop.exe", .FolderPath = subDir}))
        Dim dequeued As FolderJob = Nothing
        Check("FIFO取り出し", queue.TryDequeue(dequeued) AndAlso dequeued.FolderPath = inDir)
        Check("取り出し後は再投入可", queue.Enqueue(job1))
    End Sub
End Module
