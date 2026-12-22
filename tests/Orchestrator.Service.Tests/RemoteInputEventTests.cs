// =====================================================================================
// FILE PURPOSE (in plain terms):
//   Automated checks for parsing the remote-control input protocol. This parser sits on the
//   boundary where bytes off the network become real keystrokes and mouse clicks on someone's
//   desktop, so these tests care as much about what it REFUSES as what it accepts: junk, wrong
//   types, unknown event kinds, out-of-range coordinates, key names that aren't key names, and
//   events missing the one field that gives them meaning.
// =====================================================================================

using Orchestrator.Service.Models;   // the code being tested
using Xunit;                         // the test framework

namespace Orchestrator.Service.Tests;

public sealed class RemoteInputEventTests
{
    [Fact]
    public void MouseMove_ParsesNormalizedPosition()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"mousemove","x":0.25,"y":0.75}""", out var evt));
        Assert.Equal(RemoteInputKind.MouseMove, evt.Kind);
        Assert.Equal(0.25, evt.X, 6);
        Assert.Equal(0.75, evt.Y, 6);
    }

    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("middle")]
    public void MouseDown_AcceptsTheThreeRealButtons(string button)
    {
        Assert.True(RemoteInputEvent.TryParse($$"""{"t":"mousedown","x":0.5,"y":0.5,"button":"{{button}}"}""", out var evt));
        Assert.Equal(RemoteInputKind.MouseDown, evt.Kind);
        Assert.Equal(button, evt.Button);
    }

    [Fact]
    public void MouseDown_WithoutAButton_IsRejected()
    {
        // A press with no button can't be turned into anything meaningful, so it must not
        // silently become a left-click.
        Assert.False(RemoteInputEvent.TryParse("""{"t":"mousedown","x":0.5,"y":0.5}""", out _));
    }

    [Fact]
    public void MouseDown_WithAnUnknownButton_IsRejected()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"mousedown","x":0.5,"y":0.5,"button":"x1"}""", out _));
    }

    [Theory]
    [InlineData(-5.0, 0.0)]      // off the left/top edge
    [InlineData(42.0, 1.0)]      // way off the right/bottom edge
    public void Coordinates_AreClampedNotRejected(double given, double expected)
    {
        // Slightly-outside values are a rounding artifact of the browser scaling the canvas,
        // so they're clamped. What must never happen is a wild value reaching SendInput.
        Assert.True(RemoteInputEvent.TryParse($$"""{"t":"mousemove","x":{{given}},"y":{{given}}}""", out var evt));
        Assert.Equal(expected, evt.X, 6);
        Assert.Equal(expected, evt.Y, 6);
    }

    [Fact]
    public void WheelDelta_IsBounded()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"wheel","x":0.5,"y":0.5,"dy":100000}""", out var evt));
        Assert.Equal(30, evt.WheelDelta);   // one message can't become thousands of notches
    }

    [Fact]
    public void KeyDown_ParsesTheBrowsersKeyCode()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"keydown","code":"KeyA"}""", out var evt));
        Assert.Equal(RemoteInputKind.KeyDown, evt.Kind);
        Assert.Equal("KeyA", evt.Code);
    }

    [Fact]
    public void KeyEvent_WithoutACode_IsRejected()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"keyup"}""", out _));
    }

    [Theory]
    [InlineData("Key A")]                    // whitespace
    [InlineData("Key-A")]                    // punctuation
    [InlineData("../../etc/passwd")]         // path-ish
    [InlineData("KeyAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // longer than any real key name
    public void KeyCodes_OutsideTheExpectedVocabulary_AreRejected(string code)
    {
        Assert.False(RemoteInputEvent.TryParse($$"""{"t":"keydown","code":"{{code}}"}""", out _));
    }

    [Fact]
    public void End_IsRecognized()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"end"}""", out var evt));
        Assert.Equal(RemoteInputKind.End, evt.Kind);
    }

    [Fact]
    public void Paste_ParsesArbitraryText_UnfilteredUnlikeCode()
    {
        // Pasted text is content, not a key name — punctuation, whitespace and non-ASCII must
        // survive, unlike Code's strict letters-and-digits vocabulary.
        Assert.True(RemoteInputEvent.TryParse("""{"t":"paste","text":"héllo, world!\n"}""", out var evt));
        Assert.Equal(RemoteInputKind.PasteText, evt.Kind);
        Assert.Equal("héllo, world!\n", evt.Text);
    }

    [Fact]
    public void Paste_WithoutText_IsRejected()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"paste"}""", out _));
    }

    [Fact]
    public void Paste_WithEmptyText_IsRejected()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"paste","text":""}""", out _));
    }

    [Fact]
    public void Paste_TextLongerThanTheCap_IsTruncatedNotRejected()
    {
        var huge = new string('x', 200_000);
        Assert.True(RemoteInputEvent.TryParse($$"""{"t":"paste","text":"{{huge}}"}""", out var evt));
        Assert.Equal(100_000, evt.Text.Length);
    }

    [Fact]
    public void ClipboardRequest_IsRecognized()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"clipboard-request"}""", out var evt));
        Assert.Equal(RemoteInputKind.ClipboardRequest, evt.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]                          // valid JSON, wrong shape
    [InlineData("\"a string\"")]                     // valid JSON, wrong shape
    [InlineData("""{"t":"shutdown"}""")]             // unknown kind
    [InlineData("""{"t":123}""")]                    // wrong type for t
    [InlineData("""{"nope":"mousemove"}""")]         // no kind at all
    public void Garbage_IsRejectedWithoutThrowing(string json)
    {
        Assert.False(RemoteInputEvent.TryParse(json, out _));
    }

    [Fact]
    public void NonNumericCoordinates_DoNotBecomeMovement()
    {
        // A string where a number belongs must not be coerced; it falls back to 0, and
        // critically doesn't throw or land somewhere arbitrary on screen.
        Assert.True(RemoteInputEvent.TryParse("""{"t":"mousemove","x":"1","y":null}""", out var evt));
        Assert.Equal(0d, evt.X);
        Assert.Equal(0d, evt.Y);
    }

    // ---- file transfer messages ------------------------------------------------------

    [Fact]
    public void FilePut_DecodesBase64Payload()
    {
        var data = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        Assert.True(RemoteInputEvent.TryParse($$"""{"t":"file-put","name":"a.bin","data":"{{data}}"}""", out var evt));
        Assert.Equal(RemoteInputKind.FilePut, evt.Kind);
        Assert.Equal("a.bin", evt.FileName);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, evt.FileBytes);
    }

    [Fact]
    public void FilePut_RejectsBadBase64()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"file-put","name":"a.bin","data":"not base64!!"}""", out _));
    }

    [Theory]
    [InlineData("""{"t":"file-put","name":"","data":"QQ=="}""")]   // no name
    [InlineData("""{"t":"file-put","name":"a.bin"}""")]            // no data
    [InlineData("""{"t":"file-put","name":"a.bin","data":""}""")]  // empty data
    public void FilePut_RejectsIncomplete(string json)
    {
        Assert.False(RemoteInputEvent.TryParse(json, out _));
    }

    [Fact]
    public void FileGet_ParsesPath()
    {
        Assert.True(RemoteInputEvent.TryParse("""{"t":"file-get","name":"C:\\logs\\x.txt"}""", out var evt));
        Assert.Equal(RemoteInputKind.FileGet, evt.Kind);
        Assert.Equal(@"C:\logs\x.txt", evt.FileName);
    }

    [Fact]
    public void FileGet_RejectsMissingPath()
    {
        Assert.False(RemoteInputEvent.TryParse("""{"t":"file-get","name":""}""", out _));
    }
}
