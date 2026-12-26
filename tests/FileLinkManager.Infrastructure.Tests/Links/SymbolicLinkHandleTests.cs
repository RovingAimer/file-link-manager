using FileLinkManager.Domain.Links;
using FileLinkManager.Infrastructure.Links;
using FileLinkManager.Infrastructure.Paths;

namespace FileLinkManager.Infrastructure.Tests.Links;

public sealed class SymbolicLinkHandleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletePreservesAnEntrySwappedAfterVerification(bool directory)
    {
        var root = Directory.CreateTempSubdirectory("flm-swap-");
        try
        {
            var source = Path.Combine(root.FullName, "source");
            var link = Path.Combine(root.FullName, "link");
            var moved = Path.Combine(root.FullName, "moved");
            if (directory) Directory.CreateDirectory(source);
            else File.WriteAllText(source, "original");
            var request = new LinkRequest(source, link,
                directory ? FileLinkType.DirectorySymbolicLink : FileLinkType.FileSymbolicLink);
            var service = new WindowsFileLinkService(new WindowsPathService(), null, () =>
            {
                if (directory) Directory.Move(link, moved);
                else File.Move(link, moved);
                File.WriteAllText(link, "replacement");
            });
            var created = await service.CreateAsync(request, default);
            await service.DeleteAsync(new LinkRecord(request, created.Fingerprint!), default);
            Assert.Equal("replacement", File.ReadAllText(link));
            Assert.True(Path.Exists(source));
            Assert.False(Path.Exists(moved));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
