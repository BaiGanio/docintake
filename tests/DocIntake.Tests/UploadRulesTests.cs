using DocIntake.Core;

namespace DocIntake.Tests;

public class UploadRulesTests
{
    private static readonly byte[] Pdf = "%PDF-1.7"u8.ToArray();

    [Fact]
    public void A_real_pdf_is_accepted() =>
        Assert.Null(UploadRules.Validate("clinic-01", 1000, "application/pdf", Pdf));

    [Theory]
    [InlineData("clinic-01", 12 * 1024 * 1024, "application/pdf")]   // too big
    [InlineData("clinic-01", 1000, "text/plain")]                    // wrong type
    [InlineData("clinic-01", 1000, "image/png")]                     // says PNG, bytes are PDF
    [InlineData("../other", 1000, "application/pdf")]                // bad clinic id
    public void A_bad_upload_is_rejected(string clinicId, long length, string contentType) =>
        Assert.NotNull(UploadRules.Validate(clinicId, length, contentType, Pdf));
}