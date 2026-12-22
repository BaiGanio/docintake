using DocIntake.Core;

namespace DocIntake.Tests;

public class SmokeTests
{
    [Fact]
    public void New_document_starts_as_Received()
    {
        Assert.Equal(0, (int)DocumentStatus.Received);
    }

    [Fact]
    public void DocumentReceived_is_a_value_object()
    {
        var id = Guid.NewGuid();
        var a = new DocumentReceived(id, "clinic-01", "clinic-01/2026/12/abc.pdf", "abc");
        var b = new DocumentReceived(id, "clinic-01", "clinic-01/2026/12/abc.pdf", "abc");
        Assert.Equal(a, b);
    }
}
