using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileLinkManager.Domain.Links;
using FileLinkManager.Domain.Storage;

namespace FileLinkManager.App.Cli;

internal sealed record BatchManifest(BatchItem[] Items)
{
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 6
    };

    public static BatchManifest Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 4_194_304) throw new ArgumentException("Expected a UTF-8 manifest up to 4 MiB.");
        try
        {
            var result = JsonSerializer.Deserialize<BatchManifest>(stream, Input);
            if (result?.Items is not { Length: > 0 and <= 512 } || result.Items.Any(item => item is null))
                throw new ArgumentException("Expected 1..512 non-null items.");
            return result;
        }
        catch (JsonException e) { throw new ArgumentException($"Invalid UTF-8 batch JSON: {e.Message}", e); }
    }
}

internal sealed record BatchItem(string Op, string? Type, string? Source, string? Link,
    Guid? Id, string? Name, string? Group, bool? Confirm, bool? ConfirmMissing);

internal sealed class BatchStep(BatchItem input, int index)
{
    [JsonIgnore] public BatchItem Input { get; } = input;
    [JsonIgnore] public PersistedLinkRecord? Record { get; set; }
    [JsonIgnore] public LinkRequest Request { get; set; } = null!;
    [JsonIgnore] public LinkRecordMetadata Metadata { get; set; } = new();
    [JsonIgnore] public string Action { get; set; } = "";
    [JsonIgnore] public string RealLink { get; set; } = "";
    [JsonIgnore] public string RealSource { get; set; } = "";
    public int Index { get; } = index;
    public string Op => Input.Op;
    public Guid? Id => Record?.Id ?? Input.Id;
    public string? Link => Request?.LinkPath ?? Input.Link;
    public string? Source => Request?.SourcePath ?? Input.Source;
    public FileLinkType? Type => Request?.Type;
    public string Status { get; set; } = "not_run";
    public string? Reason { get; set; }
    public LinkStatus? Verification { get; set; }
}
