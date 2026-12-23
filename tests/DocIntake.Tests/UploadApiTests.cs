using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace DocIntake.Tests;

public class UploadApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record UploadReply(Guid Id, string Status);

    [Fact]
    public async Task Same_file_twice_gives_the_same_id()
    {
        var client = factory.CreateClient();

        var first = await client.PostAsync("/documents", Form("clinic-01", "%PDF-1.7 same"));
        var second = await client.PostAsync("/documents", Form("clinic-01", "%PDF-1.7 same"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var a = await first.Content.ReadFromJsonAsync<UploadReply>();
        var b = await second.Content.ReadFromJsonAsync<UploadReply>();
        Assert.Equal(a!.Id, b!.Id);
        Assert.Equal("Received", a.Status);
    }

    [Fact]
    public async Task Same_file_from_two_clinics_gives_two_documents()
    {
        var client = factory.CreateClient();

        var a = await client.PostAsync("/documents", Form("clinic-a", "%PDF-1.7 shared"));
        var b = await client.PostAsync("/documents", Form("clinic-b", "%PDF-1.7 shared"));

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);

        // The list shows only the documents of the clinic you ask for.
        var idA = (await a.Content.ReadFromJsonAsync<UploadReply>())!.Id;
        var list = await client.GetFromJsonAsync<UploadReply[]>("/documents?clinicId=clinic-a");
        Assert.Equal(idA, Assert.Single(list!).Id);
    }

    private static MultipartFormDataContent Form(string clinicId, string content)
    {
        var file = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        return new MultipartFormDataContent
        {
            { new StringContent(clinicId), "clinicId" },
            { file, "file", "sample.pdf" }
        };
    }
}