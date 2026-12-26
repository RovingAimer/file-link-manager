using FileLinkManager.Domain.Errors;
using FileLinkManager.Domain.Links;
using FileLinkManager.Infrastructure.Native;

namespace FileLinkManager.Infrastructure.Links;

public sealed partial class WindowsFileLinkService
{
    private Task<LinkInspection> CreateSymbolicLinkAsync(
        FileLinkType linkType,
        string normalizedSourcePath,
        string normalizedSourceComparisonPath,
        string normalizedLinkPath)
    {
        var symbolicLinkFlags = linkType == FileLinkType.DirectorySymbolicLink
            ? NativeConstants.SymbolicLinkFlagDirectory
            : NativeConstants.SymbolicLinkFlagFile;
        if (!NativeMethods.CreateSymbolicLink(
                normalizedLinkPath,
                normalizedSourcePath,
                symbolicLinkFlags | NativeConstants.SymbolicLinkFlagAllowUnprivilegedCreate))
        {
            throw WindowsFileIdentityReader.CreateWin32Exception("CreateSymbolicLinkW", normalizedLinkPath);
        }

        ReparsePointInfo reparsePoint;
        try
        {
            reparsePoint = reparsePointReader.Read(normalizedLinkPath);
        }
        catch (FileLinkException exception)
        {
            throw new FileLinkException(
                "CreateSymbolicLinkW",
                normalizedLinkPath,
                $"The symbolic link was created but could not be verified. {exception.Message}");
        }

        if (reparsePoint.Tag != NativeConstants.IoReparseTagSymbolicLink ||
            reparsePoint.FileLinkType != linkType ||
            !string.Equals(
                reparsePoint.TargetPath,
                normalizedSourceComparisonPath,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new FileLinkException(
                "CreateSymbolicLinkW",
                normalizedLinkPath,
                "The symbolic link was created but remains unverified: the reparse tag, link type, or normalized target does not match the validated request.");
        }

        return Task.FromResult(CreateReparseLinkInspection(
            normalizedLinkPath,
            reparsePoint,
            LinkStatus.Valid,
            null,
            normalizedLinkPath));
    }

    private Task DeleteSymbolicLinkAsync(LinkRecord record, bool directory)
    {
        var path = record.Request.LinkPath;
        var expected = record.CreationFingerprint;
        var operation = directory ? "RemoveDirectoryW" : "DeleteFileW";
        using var handle = TryOpenReparseHandleForDelete(path);
        if (handle is null) return Task.CompletedTask;

        var attributes = reparsePointReader.GetHandleAttributes(handle, path);
        if ((attributes & FileAttributes.ReparsePoint) == 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
        {
            throw new FileLinkException(operation, path, "Conflict: the entry is not the expected symbolic link type.");
        }

        var current = reparsePointReader.Read(handle, path);
        if (expected.ReparseTag != NativeConstants.IoReparseTagSymbolicLink ||
            current.FileLinkType != record.Request.Type || current.Tag != expected.ReparseTag ||
            string.IsNullOrWhiteSpace(expected.NormalizedTargetPath) ||
            !string.Equals(current.TargetPath, expected.NormalizedTargetPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new FileLinkException(operation, path, "Conflict: the symbolic link tag, type or target changed.");
        }

        beforeReparseDisposition?.Invoke();
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (!NativeMethods.SetFileInformationByHandle(handle, NativeConstants.FileDispositionInfo,
            ref disposition, (uint)System.Runtime.InteropServices.Marshal.SizeOf<FileDispositionInfo>()))
        {
            throw WindowsFileIdentityReader.CreateWin32Exception("SetFileInformationByHandle", path);
        }
        return Task.CompletedTask;
    }
}
