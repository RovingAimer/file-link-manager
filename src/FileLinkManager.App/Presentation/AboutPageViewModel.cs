using System.IO;
using FileLinkManager.App.Cli;
using FileLinkManager.App.Presentation.Commands;
using FileLinkManager.App.Presentation.Dialogs;
using FileLinkManager.Application.Abstractions;

namespace FileLinkManager.App.Presentation;

public sealed class AboutPageViewModel : ObservableObject
{
    private readonly IFileExplorerService fileExplorerService;
    private readonly SkillFiles skills = SkillFiles.Current();
    private string? resultMessage;

    public AboutPageViewModel(
        IDeviceIdentityProvider deviceIdentityProvider,
        string dataRootPath,
        IFileExplorerService fileExplorerService)
    {
        ArgumentNullException.ThrowIfNull(deviceIdentityProvider);
        this.fileExplorerService = fileExplorerService ?? throw new ArgumentNullException(nameof(fileExplorerService));
        if (string.IsNullOrWhiteSpace(dataRootPath))
        {
            throw new ArgumentException("A data root path is required.", nameof(dataRootPath));
        }

        var device = deviceIdentityProvider.GetCurrent();
        DataRootPath = Path.GetFullPath(dataRootPath);
        DataFilePath = Path.Combine(DataRootPath, "link-records.json");
        BackupFilePath = Path.Combine(DataRootPath, "link-records.json.bak");
        DeviceDisplayName = device.DisplayName;
        DeviceKeySummary = device.DeviceKey.Length <= 12
            ? device.DeviceKey
            : device.DeviceKey[..12];
        VersionText = typeof(AboutPageViewModel).Assembly.GetName().Version!.ToString(3);
        SkillCommand = new RelayCommand(ApplySkill);
        OpenDataFolderCommand = new RelayCommand(_ => OpenDataFolder());
    }

    public string VersionText { get; }

    public string DeviceDisplayName { get; }

    public string DeviceKeySummary { get; }

    public string DataRootPath { get; }

    public string DataFilePath { get; }

    public string BackupFilePath { get; }

    public string? ResultMessage
    {
        get => resultMessage;
        private set => SetField(ref resultMessage, value);
    }

    public RelayCommand SkillCommand { get; }

    public string SkillStatus => skills.Status;

    private void ApplySkill(object? action)
    {
        try
        {
            var path = skills.Apply((string)action!);
            ResultMessage = action as string == "uninstall" ? "已移除用户 Skill，保留程序旁的通用副本。" : $"已保存到 {path}";
        }
        catch (Exception e)
        {
            ResultMessage = $"操作失败：{e.Message}";
        }
        OnPropertyChanged(nameof(SkillStatus));
    }

    public RelayCommand OpenDataFolderCommand { get; }

    private void OpenDataFolder()
    {
        try
        {
            fileExplorerService.OpenFolder(DataRootPath);
            ResultMessage = "已打开数据目录（包含备份文件）。";
        }
        catch (Exception exception)
        {
            ResultMessage = $"打开数据目录失败：{exception.Message}";
        }
    }

}
