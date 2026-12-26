using SignalDx.Logging;
using Xunit;

namespace SignalDx.Tests;

public class LotwClientTests
{
    [Fact]
    public void AcceptedMarker_IsSuccess()
    {
        var (ok, msg) = LotwClient.InterpretUploadResponse(200,
            "<html><!-- .UPL. accepted --><!-- .UPLMESSAGE. QSO record accepted --></html>");
        Assert.True(ok);
        Assert.Equal("LoTW OK", msg);
    }

    [Fact]
    public void RejectedMarker_IsFailureEvenOnHttp200()
    {
        var (ok, msg) = LotwClient.InterpretUploadResponse(200,
            "<html><!-- .UPL. rejected --><!-- .UPLMESSAGE. Unable to open file --></html>");
        Assert.False(ok);
        Assert.Contains("Unable to open file", msg);
    }

    [Fact]
    public void MissingMarker_IsFailure()
    {
        var (ok, msg) = LotwClient.InterpretUploadResponse(200, "<html>thanks</html>");
        Assert.False(ok);
        Assert.Contains("LoTW", msg);
    }
}
