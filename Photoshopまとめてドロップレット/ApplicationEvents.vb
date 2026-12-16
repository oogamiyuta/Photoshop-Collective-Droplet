Imports Microsoft.VisualBasic.ApplicationServices

Namespace My
    Partial Friend Class MyApplication
        ' --selftest [--selftest-out=<path>] で自己検証だけ実行して終了する
        Private Sub MyApplication_Startup(sender As Object, e As StartupEventArgs) Handles Me.Startup
            Dim outPath As String = Nothing
            Dim runSelftest = False
            For Each arg In e.CommandLine
                If arg = "--selftest" Then
                    runSelftest = True
                ElseIf arg.StartsWith("--selftest-out=") Then
                    outPath = arg.Substring("--selftest-out=".Length)
                End If
            Next
            If runSelftest Then
                Environment.ExitCode = SelfTest.Run(outPath)
                e.Cancel = True
            End If
        End Sub
    End Class
End Namespace
