using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Asgard.Hermod.UI.Models;

/// <summary>同步配置只保存稳定实例标识、库、架构和比较选项；执行授权仅在当前窗口中有效。</summary>
internal sealed record DatabaseSyncProfile(int Version, DatabaseSyncEndpoint Source, DatabaseSyncEndpoint Target, DatabaseSyncMode Mode)
{
    private const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>保存的勾选身份只能筛选新比较结果；空列表代表全部跳过，未设置代表首次比较。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? IncludedChanges { get; init; }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter<DatabaseSyncMode>(allowIntegerValues: false) }
    };

    internal static async Task<DatabaseSyncProfile> LoadAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is 0 or > MaximumBytes) throw Text.Exception("DbSyncProfileInvalid");
        DatabaseSyncProfile? profile;
        try { profile = await JsonSerializer.DeserializeAsync<DatabaseSyncProfile>(file, Options, token); }
        catch (JsonException) { throw Text.Exception("DbSyncProfileInvalid"); }
        if (profile is not { Version: 1 } || !Enum.IsDefined(profile.Mode) || !Valid(profile.Source) ||
            !Valid(profile.Target) || profile.Source == profile.Target || profile.IncludedChanges?.Any(string.IsNullOrEmpty) == true) throw Text.Exception("DbSyncProfileInvalid");
        return profile;
    }

    internal async Task SaveAsync(string path, CancellationToken token)
    {
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        // 同目录完整写入再替换，避免取消或磁盘写满时损坏用户原先保存的配置。
        bool ownsTemp = false;
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                await JsonSerializer.SerializeAsync(file, this, Options, token);
                if (file.Length > MaximumBytes) throw Text.Exception("DbSyncProfileTooLarge");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            ownsTemp = false;
        }
        finally { if (ownsTemp) File.Delete(temp); }
    }

    private static bool Valid(DatabaseSyncEndpoint? endpoint) => endpoint is not null && !string.IsNullOrWhiteSpace(endpoint.InstanceId)
        && !string.IsNullOrEmpty(endpoint.Database) && !string.IsNullOrEmpty(endpoint.Schema);
}
