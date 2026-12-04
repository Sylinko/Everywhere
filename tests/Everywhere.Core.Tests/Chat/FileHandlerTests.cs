using System.Text.RegularExpressions;
using Everywhere.Chat.Plugins.BuiltIn.FileSystem;
using Everywhere.Common;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Everywhere.Core.Tests.Chat;

public class FileHandlerTests
{
    [Test]
    public async Task Factory_UsesRegistrationOrder()
    {
        var first = new TestHandler(true);
        var second = new TestHandler(true);
        var factory = new FileHandlerContextFactory([first, second]);

        var context = await factory.CreateAsync("anything", Path.GetTempPath());

        Assert.Multiple(() =>
        {
            Assert.That(context.Handler, Is.SameAs(first));
            Assert.That(first.MatchCount, Is.EqualTo(1));
            Assert.That(second.MatchCount, Is.Zero);
        });
    }

    [Test]
    public async Task Factory_RejectsUnknownUri()
    {
        var factory = CreateLocalFactory();

        await Assert.ThrowsAsync<HandledException>(async () =>
            await factory.CreateAsync("unknown://resource/file.txt", Path.GetTempPath()));
    }

    [Test]
    public async Task Factory_NewFileIsText_EvenWithPdfExtension()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "%23.pdf");

        var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());

        Assert.Multiple(() =>
        {
            Assert.That(context.Handler, Is.TypeOf<TextFileHandler>());
            Assert.That(context.Path, Is.EqualTo(path));
            Assert.That(File.Exists(path), Is.False);
        });
    }

    [Test]
    public async Task Factory_PdfMagicWinsOverDisguisedExtension()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        await File.WriteAllBytesAsync(path, "%PDF-not-a-complete-pdf"u8.ToArray());
        try
        {
            var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());

            Assert.That(context.Handler, Is.TypeOf<PdfFileHandler>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Factory_BinaryAndDirectoryUseFallback()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var file = Path.Combine(directory, "data.bin");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(file, Enumerable.Range(0, 256).Select(value => (byte)value).ToArray());
        try
        {
            var factory = CreateLocalFactory();
            var binary = await factory.CreateAsync(file, directory);
            var folder = await factory.CreateAsync(directory, directory);

            Assert.Multiple(() =>
            {
                Assert.That(binary.Handler, Is.TypeOf<BinaryFileHandler>());
                Assert.That(folder.Handler, Is.TypeOf<BinaryFileHandler>());
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task BinaryHandler_ClampsExtremeNegativeOffset()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        var bytes = new byte[] { 0, 1, 2, 3, 4 };
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());
            var result = await context.Handler.ReadAsync(context, int.MinValue, 4, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result.Offset, Is.EqualTo(1));
                Assert.That(result.Items.Single().Content, Is.EqualTo("00-01-02-03"));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task TextHandler_SearchTracksLineNumbersAcrossMatches()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(path, "prefix\nneedle first\nmiddle\nneedle second\n");
        try
        {
            var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());
            var result = await context.Handler.SearchContentAsync(
                context,
                new Regex("needle", RegexOptions.CultureInvariant),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result.Matches.Select(match => match.Line), Is.EqualTo(new[] { 2, 4 }));
                Assert.That(result.Matches.Select(match => match.Preview), Is.EqualTo(new[] { "needle first", "needle second" }));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task PdfHandler_ReadsLogicalLinesAcrossPages_WithPageMetadata()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var firstPage = builder.AddPage(PageSize.A4);
        firstPage.AddText("page one first", 12, new PdfPoint(50, 750), font);
        firstPage.AddText("page one second", 12, new PdfPoint(50, 720), font);
        var secondPage = builder.AddPage(PageSize.A4);
        secondPage.AddText("page two first", 12, new PdfPoint(50, 750), font);
        secondPage.AddText("page two second", 12, new PdfPoint(50, 720), font);
        await File.WriteAllBytesAsync(path, builder.Build());
        try
        {
            var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());
            var result = await context.Handler.ReadAsync(context, 2, 2, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(context.Handler, Is.TypeOf<PdfFileHandler>());
                Assert.That(result.Items, Has.Count.EqualTo(2));
                Assert.That(result.Items[0].PageNumber, Is.EqualTo(1));
                Assert.That(result.Items[1].PageNumber, Is.EqualTo(2));
                Assert.That(result.Metadata["totalPages"], Is.EqualTo(2));
                Assert.That(result.HasMore, Is.True);
                Assert.That(result.NextOffset, Is.EqualTo(4));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task PdfHandler_DiagnosesEmptyAndDamagedDocuments()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var emptyPath = Path.Combine(directory, "empty.pdf");
        var damagedPath = Path.Combine(directory, "damaged.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        await File.WriteAllBytesAsync(emptyPath, builder.Build());
        await File.WriteAllBytesAsync(damagedPath, "%PDF-damaged"u8.ToArray());
        try
        {
            var factory = CreateLocalFactory();
            var empty = await factory.CreateAsync(emptyPath, directory);
            var damaged = await factory.CreateAsync(damagedPath, directory);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(
                    (await Assert.ThrowsAsync<HandledException>(async () =>
                        await empty.Handler.ReadAsync(empty, 1, 10, CancellationToken.None)))!.Message,
                    Does.Contain("no extractable text"));
                Assert.That(
                    (await Assert.ThrowsAsync<HandledException>(async () =>
                        await damaged.Handler.ReadAsync(damaged, 1, 10, CancellationToken.None)))!.Message,
                    Does.Contain("damaged"));
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task TextHandler_ReadAndSearch_SucceedsWhileWriterHoldsOpenHandle()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log");
        try
        {
            await using (var writer = new FileStream(
                             path,
                             FileMode.Create,
                             FileAccess.ReadWrite,
                             FileShare.ReadWrite | FileShare.Delete))
            await using (var streamWriter = new StreamWriter(writer, leaveOpen: true))
            {
                await streamWriter.WriteLineAsync("first line");
                await streamWriter.WriteLineAsync("target log entry");
                await streamWriter.FlushAsync();

                var factory = CreateLocalFactory();
                var context = await factory.CreateAsync(path, Path.GetTempPath());
                var readResult = await context.Handler.ReadAsync(context, 1, 10, CancellationToken.None);
                var searchResult = await context.Handler.SearchContentAsync(
                    context,
                    new Regex("target", RegexOptions.CultureInvariant),
                    CancellationToken.None);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(context.Handler, Is.TypeOf<TextFileHandler>());
                    Assert.That(readResult.Items.Select(item => item.Content), Is.EqualTo((string[])["first line", "target log entry"]));
                    Assert.That(searchResult.Matches.Single().Preview, Is.EqualTo("target log entry"));
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task BinaryHandler_Read_SucceedsWhileWriterHoldsOpenHandle()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        byte[] payload = [0x00, 0x01, 0xFF, 0xFE, 0x00, 0x02];
        try
        {
            await using (var writer = new FileStream(
                             path,
                             FileMode.Create,
                             FileAccess.ReadWrite,
                             FileShare.ReadWrite | FileShare.Delete))
            {
                await writer.WriteAsync(payload);
                await writer.FlushAsync();

                var context = await CreateLocalFactory().CreateAsync(path, Path.GetTempPath());
                var readResult = await context.Handler.ReadAsync(context, 1, payload.Length, CancellationToken.None);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(context.Handler, Is.TypeOf<BinaryFileHandler>());
                    Assert.That(readResult.Items.Single().Content, Is.EqualTo("00-01-FF-FE-00-02"));
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static FileHandlerContextFactory CreateLocalFactory() =>
        new([new PdfFileHandler(), new TextFileHandler(), new BinaryFileHandler()]);

    private sealed class TestHandler(bool result) : FileHandler
    {
        public int MatchCount { get; private set; }

        public override ValueTask<FileHandlerContext?> TryCreateContextAsync(
            string path,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            MatchCount++;
            return ValueTask.FromResult(result ? new FileHandlerContext(this, path, workingDirectory) : null);
        }
    }
}