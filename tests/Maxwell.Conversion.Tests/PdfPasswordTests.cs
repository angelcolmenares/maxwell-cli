namespace Maxwell.Conversion.Tests;

/// <summary>Protected copies of report.pdf (made with qpdf - see make_pdfs.py), opened with and without their password.</summary>
public sealed class PdfPasswordTests : IDisposable
{
    private readonly string _cacheDirectory = Directory.CreateTempSubdirectory("maxwell-pdf-cache-").FullName;

    private static string Fixture(string name) => Path.Combine(ConversionGoldenTests.FixturesDirectory(), name);

    private static Task<string> Expected() => File.ReadAllTextAsync(Fixture("report.pdf.md"));

    [Theory]
    [InlineData("report-locked.pdf")] // AES-256
    [InlineData("report-locked-rc4.pdf")] // RC4, as older software writes
    public async Task An_open_password_is_needed_and_opens_it(string fixture)
    {
        var missing = await Assert.ThrowsAsync<DocumentPasswordException>(() => DocumentConverters.Default.ConvertFileAsync(Fixture(fixture)));
        Assert.False(missing.PasswordGiven);
        Assert.Equal($"{fixture} is password-protected", missing.Message);

        var wrong = await Assert.ThrowsAsync<DocumentPasswordException>(() => DocumentConverters.Default.ConvertFileAsync(Fixture(fixture), password: "nope"));
        Assert.True(wrong.PasswordGiven);

        var markdown = await DocumentConverters.Default.ConvertFileAsync(Fixture(fixture), password: "s3cret");
        Assert.Equal((await Expected()).ReplaceLineEndings("\n"), markdown);
    }

    [Fact]
    public async Task A_permissions_password_alone_doesnt_stop_reading() =>
        Assert.Equal((await Expected()).ReplaceLineEndings("\n"), await DocumentConverters.Default.ConvertFileAsync(Fixture("report-restricted.pdf")));

    [Fact]
    public async Task What_a_password_opened_is_never_cached()
    {
        var converters = DocumentConverters.Default.WithCache(new ConversionCache(_cacheDirectory));

        await converters.ConvertFileAsync(Fixture("report-locked.pdf"), password: "s3cret");
        Assert.Empty(Directory.EnumerateFiles(_cacheDirectory, "*", SearchOption.AllDirectories));

        await converters.ConvertFileAsync(Fixture("report.pdf"));
        Assert.NotEmpty(Directory.EnumerateFiles(_cacheDirectory, "*", SearchOption.AllDirectories)); // the cache does work
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_cacheDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
