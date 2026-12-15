namespace Asgard.Hermod.ObjectStorage.Abstractions.Clients;

/// <summary>支持读取仓库预定义 ACL 的连接器能力。</summary>
public interface IObjectStorageBucketAccessClient : IObjectStorageClient
{
    /// <summary>在仓库所在区域读取仓库 ACL。</summary>
    Task<ObjectStorageBucketAccessMode> GetBucketAccessModeAsync(string bucket, CancellationToken cancellationToken);
}
