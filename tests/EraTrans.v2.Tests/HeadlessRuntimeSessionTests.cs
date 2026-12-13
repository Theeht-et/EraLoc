using MinorShift.Emuera.Headless;
using Xunit;
using Xunit.Abstractions;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class HeadlessRuntimeSessionTests
{
    private readonly ITestOutputHelper _out;
    public HeadlessRuntimeSessionTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void HeadlessRuntimeSession_Executes_LineCount_Wait_Input_TextBox_And_MemorySnapshot()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"era_headless_rt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "CSV", "GAMEBASE.CSV"),
                "コード,1\nバージョン,1000\nタイトル,HeadlessTest\n");

            File.WriteAllText(Path.Combine(tmpDir, "ERB", "MAIN.ERB"), """
                @SYSTEM_TITLE
                ADDVOIDCHARA
                FLAG:0 = 10
                WHILE LINECOUNT < 5
                    PRINTL 填充行
                WEND
                WAIT
                TWAIT 500, 1
                PRINTFORML 文本框:{STRLENS(GETTEXTBOX())}
                PRINTBUTTON "[1] 加100", 1
                PRINTL
                INPUT
                IF RESULT == 1
                    FLAG:0 += 100
                ENDIF
                PRINTFORML 当前FLAG:{FLAG:0}
                INPUT
                QUIT
                """);

            using var session = new HeadlessRuntimeSession();
            Assert.True(session.Initialize(tmpDir));

            // 1. 标题启动：LineCount 循环正常退出、WAIT/TWAIT 自动跳过、停在第一个 INPUT
            var step1 = session.BeginTitle();
            _out.WriteLine($"Synth step1: wait={step1.IsWaitingForInput} ({step1.PendingInputType}), waits={step1.WaitSkippedCount}, lines=[{string.Join(" | ", step1.OutputLines)}], errs=[{string.Join(" | ", step1.Errors)}]");
            Assert.Empty(step1.Errors);
            Assert.True(step1.IsWaitingForInput);
            Assert.True(step1.WaitSkippedCount >= 2);
            Assert.Contains(step1.Buttons, b => b.Value == "1" && b.Text == "[1] 加100");
            Assert.True(session.MeasureDisplayWidth("中文ABC") > 0);

            // 2. 在第一个 INPUT 前拍下 MemoryStream 快照
            byte[] snapBeforeChoice = session.CaptureSnapshot();
            Assert.True(snapBeforeChoice.Length > 0);

            // 3. 发送 1 -> FLAG:0 变为 110
            var step2 = session.SendInteger(1);
            Assert.Empty(step2.Errors);
            Assert.Contains(step2.OutputLines, l => l.Contains("当前FLAG:110"));

            // 4. 恢复快照并发送 0 -> FLAG:0 保持 10（验证内存回滚有效）
            session.RestoreSnapshot(snapBeforeChoice);
            var step1Again = session.BeginTitle();
            Assert.Empty(step1Again.Errors);
            var stepAlt = session.SendInteger(0);
            Assert.Empty(stepAlt.Errors);
            Assert.Contains(stepAlt.OutputLines, l => l.Contains("当前FLAG:10"));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

}
