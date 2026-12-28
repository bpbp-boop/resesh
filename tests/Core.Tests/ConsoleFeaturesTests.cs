using System.Text;
using Resesh.Core.Backend;
using Resesh.Core.Input;
using Resesh.Core.Models;

namespace Resesh.Core.Tests;

public sealed class ConsoleFeaturesTests
{
    [Fact]
    public void SendStringDecodesEscapesAndCredentials()
    {
        var bytes = TerminalSendString.Decode(@"\s@host\r\e\x1b\101\\ \w", "ops", "s3cret");

        Assert.Equal([.. Encoding.UTF8.GetBytes("ops@host\r"), 0x1B, 0x1B, (byte)'A', (byte)'\\', (byte)' ', .. Encoding.UTF8.GetBytes("s3cret")], bytes);
        Assert.Equal(Encoding.UTF8.GetBytes("café"), TerminalSendString.Decode("café"));
        Assert.NotNull(TerminalSendString.Validate(@"\x1"));
        Assert.NotNull(TerminalSendString.Validate(@"\"));
        Assert.NotNull(TerminalSendString.Validate(@"\q"));
        Assert.Null(TerminalSendString.Validate(@"\r\n\x00\000\s\w"));
        Assert.NotNull(TerminalSendString.Validate(@"\s", allowUsername: false));
        Assert.NotNull(TerminalSendString.Validate(@"\w", allowSecret: false));
        Assert.Null(TerminalSendString.Validate(@"\\s \w", allowUsername: false));
    }

    [Fact]
    public void AntiIdleValidatesKindAndPayload()
    {
        Assert.Null(new AntiIdleSettings { Enabled = true, IntervalSeconds = 60, Text = " " }.Validate(SessionKind.Serial));
        Assert.Equal("Protocol NO-OP is available for SSH and Telnet only.",
            new AntiIdleSettings { Enabled = true, Mode = AntiIdleMode.NoOp }.Validate(SessionKind.Serial));
        Assert.Null(new AntiIdleSettings { Enabled = true, Mode = AntiIdleMode.NoOp }.Validate(SessionKind.Ssh));
        Assert.NotNull(new AntiIdleSettings { Enabled = true, IntervalSeconds = 0 }.Validate(SessionKind.Ssh));
        Assert.NotNull(new AntiIdleSettings { Enabled = true, Text = @"\x1" }.Validate(SessionKind.Ssh));
        Assert.NotNull(new AntiIdleSettings { Enabled = true, Text = "" }.Validate(SessionKind.Ssh));
        Assert.Null(new AntiIdleSettings { Enabled = false, IntervalSeconds = 0, Text = @"\x1" }.Validate(SessionKind.Ssh));
    }

    [Fact]
    public void LogonAutomationMatchesAcrossChunksAndSubstitutesCredentials()
    {
        var sent = new List<string>();
        var runner = new LogonAutomation(
            [
                new LogonAction { Expect = "Login:", Send = @"\s" },
                new LogonAction { Expect = "Password:", Send = @"\w", Hidden = true },
                new LogonAction { Expect = ">", Send = "dir" },
            ],
            initialCarriageReturn: true,
            bytes => sent.Add(Encoding.UTF8.GetString(bytes)),
            username: "admin",
            secret: "s3cret");

        // Output arriving before Start is buffered rather than losing the prompt.
        runner.Receive("banner\r\nLogin:"u8);
        runner.Start();
        Assert.Equal(["\r", "admin\r"], sent);
        Assert.Equal(1, runner.NextAction);

        runner.Receive("pass"u8);
        Assert.Equal(["\r", "admin\r"], sent);
        runner.Receive("word:"u8);
        Assert.Equal(["\r", "admin\r", "s3cret\r"], sent);

        runner.Receive("router>"u8);
        Assert.Equal(["\r", "admin\r", "s3cret\r", "dir\r"], sent);
        Assert.False(runner.IsActive);
    }

    [Fact]
    public void LogonAutomationAcceptsInitialCarriageReturnWithoutActions()
    {
        var sent = new List<string>();
        var runner = new LogonAutomation([], initialCarriageReturn: true,
            bytes => sent.Add(Encoding.UTF8.GetString(bytes)));

        runner.Start();
        runner.Start();

        Assert.Equal(["\r"], sent);
        Assert.False(runner.IsActive);
    }

    [Fact]
    public void LogonAutomationProcessesPromptBeforeApplyingBufferLimit()
    {
        var sent = new List<string>();
        var runner = new LogonAutomation([new LogonAction { Expect = "Login:", Send = "admin" }],
            initialCarriageReturn: false, bytes => sent.Add(Encoding.UTF8.GetString(bytes)));
        runner.Start();

        runner.Receive(Encoding.UTF8.GetBytes("Login:" + new string('x', 16384)));

        Assert.Equal(["admin\r"], sent);
        Assert.False(runner.IsActive);
    }

    [Fact]
    public void LogonAutomationValidateRejectsMissingCredentials()
    {
        var action = new LogonAction { Expect = "Password:", Send = @"\w" };

        Assert.NotNull(LogonAutomation.Validate([action], "admin", null));
        Assert.Null(LogonAutomation.Validate([action], "admin", "secret"));
        Assert.NotNull(LogonAutomation.Validate([new LogonAction { Send = @"\s" }], null, "secret"));
        Assert.NotNull(LogonAutomation.Validate([new LogonAction { Expect = @"\w", Send = "x" }], "admin", "secret"));
    }

    [Fact]
    public void LogonAutomationPreservesEarlyPromptAfterLeadingEmptyExpectation()
    {
        var sent = new List<string>();
        var runner = new LogonAutomation(
            [new LogonAction { Send = "enable" }, new LogonAction { Expect = "Password:", Send = "secret" }],
            initialCarriageReturn: false,
            bytes => sent.Add(Encoding.UTF8.GetString(bytes)));

        runner.Receive(Encoding.UTF8.GetBytes("Password:" + new string('x', 16384)));
        runner.Start();

        Assert.Equal(["enable\r", "secret\r"], sent);
        Assert.False(runner.IsActive);
    }

    [Fact]
    public void LogonAutomationEmptyExpectRunsLeadingActionsInOrder()
    {
        var sent = new List<string>();
        var runner = new LogonAutomation(
            [new LogonAction { Send = "enable" }, new LogonAction { Expect = "Password:", Send = "secret" }],
            initialCarriageReturn: false,
            bytes => sent.Add(Encoding.UTF8.GetString(bytes)),
            username: "admin");

        runner.Start();
        Assert.Equal(["enable\r"], sent);
        Assert.True(runner.IsActive);
        runner.Receive("password:"u8);
        Assert.Equal(["enable\r", "secret\r"], sent);
        Assert.False(runner.IsActive);
    }

    [Fact]
    public void CompatibilityFilterStripsBitTranslatesCrAndAnswersEnq()
    {
        var filter = new TerminalCompatibilityFilter(new TerminalCompatibility
        {
            StripEighthBit = true,
            TranslateCrToCrLf = true,
            Answerback = "ok",
        });

        var first = filter.Output([0xC1, 0x0D], out var answerback);
        Assert.Equal("A\r\n"u8.ToArray(), first);
        Assert.Null(answerback);

        var second = filter.Output("\nB\x05"u8, out answerback);
        Assert.Equal("B\x05"u8.ToArray(), second);
        Assert.Equal("ok"u8.ToArray(), answerback);

        filter.Output("\x05\x05"u8, out var repeated);
        Assert.Equal("okok"u8.ToArray(), repeated);

        var unchanged = new TerminalCompatibilityFilter(null).Output("raw"u8, out var none);
        Assert.Null(unchanged);
        Assert.Null(none);
    }

    [Fact]
    public async Task PastePromptWaiterMatchesAcrossChunksAndTimesOut()
    {
        var waiter = new PastePromptWaiter("router#");
        waiter.Feed("router"u8);
        Assert.False(await waiter.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
        // The timeout cleared the partial prompt; a new complete prompt still matches.
        waiter.Feed("Router# "u8);
        Assert.True(await waiter.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));

        waiter.Reset();
        var wait = waiter.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        waiter.Feed("prompt: router"u8);
        waiter.Feed("#"u8);
        Assert.True(await wait);

        // A prompt at the start of an oversized chunk must not be trimmed away first.
        waiter.Reset();
        waiter.Feed(Encoding.UTF8.GetBytes("router#" + new string('x', 8192)));
        Assert.True(await waiter.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));

        // Output arriving before the wait begins is remembered too.
        waiter.Reset();
        waiter.Feed("router#"u8);
        Assert.True(await waiter.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
    }
}
