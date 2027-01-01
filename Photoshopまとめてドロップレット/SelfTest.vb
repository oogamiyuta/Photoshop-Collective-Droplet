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

        ' 出力検証: 新規生成・更新・未生成を更新時刻の前後比較で判定する
        Dim outputDir = Path.Combine(root, "output")
        Directory.CreateDirectory(outputDir)
        Dim updatedOutput = Path.Combine(outputDir, "updated.jpg")
        Dim unchangedOutput = Path.Combine(outputDir, "unchanged.jpg")
        File.WriteAllText(updatedOutput, "old")
        File.WriteAllText(unchangedOutput, "old")
        Dim oldTime = New DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        File.SetLastWriteTimeUtc(updatedOutput, oldTime)
        Dim outputBefore = DropletJobLogic.SnapshotOutputFiles(outputDir)
        File.WriteAllText(Path.Combine(outputDir, "new.jpg"), "new")
        File.SetLastWriteTimeUtc(updatedOutput, oldTime.AddMinutes(1))
        Dim outputAfter = DropletJobLogic.SnapshotOutputFiles(outputDir)
        Dim newInput = Path.Combine(root, "new.png")
        Dim updatedInput = Path.Combine(root, "updated.png")
        Dim unchangedInput = Path.Combine(root, "unchanged.png")
        Dim missingInput = Path.Combine(root, "missing.png")
        Dim ungenerated = DropletJobLogic.FindUngeneratedFiles(
            {newInput, updatedInput, unchangedInput, missingInput}, outputBefore, outputAfter)
        Check("出力の新規生成を検出", Not ungenerated.Contains(newInput))
        Check("出力の更新を検出", Not ungenerated.Contains(updatedInput))
        Check("出力の未生成を検出", ungenerated.Count = 2 AndAlso
              ungenerated.Contains(unchangedInput) AndAlso ungenerated.Contains(missingInput))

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

        ' 開始前チェック (Hub 548): ドロップレット実行ファイルと処理対象フォルダの実在を点検する
        Dim fakeExe = Path.Combine(root, "drop.exe")
        File.WriteAllText(fakeExe, "x")
        Check("開始前チェック合格", DropletJobLogic.BuildPreRunCheck(fakeExe, {inDir}).IsOk)
        Check("開始前チェック未選択", Not DropletJobLogic.BuildPreRunCheck("", {inDir}).IsOk)
        Check("開始前チェック存在しない実行ファイル", Not DropletJobLogic.BuildPreRunCheck(Path.Combine(root, "none.exe"), {inDir}).IsOk)
        Check("開始前チェック.exeでない", Not DropletJobLogic.BuildPreRunCheck(Path.Combine(inDir, "b.txt"), {inDir}).IsOk)
        Check("開始前チェック存在しないフォルダ", Not DropletJobLogic.BuildPreRunCheck(fakeExe, {Path.Combine(root, "missing-folder")}).IsOk)
        Dim preRunMulti = DropletJobLogic.BuildPreRunCheck(Path.Combine(root, "none.exe"), {Path.Combine(root, "missing-folder")})
        Check("開始前チェック問題を複数収集", preRunMulti.Problems.Count = 2)

        ' プロファイル書き出し/読み込み/検証 (Hub 489)
        Check("プロファイル検証全件合格", MappingProfileSelfTest.RunAll().Count = 0)

        ' フォルダ単位のタイムアウトと保留 (Hub 372)
        Dim startedAt As New DateTime(2026, 1, 1)
        Check("タイムアウト直前", Not DropletJobLogic.IsFolderTimedOut(startedAt, startedAt.AddMinutes(30).AddTicks(-1), 30))
        Check("タイムアウト超過", DropletJobLogic.IsFolderTimedOut(startedAt, startedAt.AddMinutes(30).AddTicks(1), 30))
        Check("タイムアウト無効", Not DropletJobLogic.IsFolderTimedOut(startedAt, startedAt.AddDays(1), 0))
        Dim held As New HeldFolderJobs()
        Dim heldJob As New FolderJob With {.DropletPath = "drop.exe", .FolderPath = inDir}
        heldJob.Files.Add("image.png")
        held.Add(heldJob, "タイムアウト", startedAt)
        held.Add(heldJob, "重複", startedAt)
        Check("保留の重複除去", held.Count = 1 AndAlso held.Items(0).FileCount = 1)
        Check("保留一覧", held.FormatSummary().Contains(inDir) AndAlso held.FormatSummary().Contains("保留"))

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
