namespace Asgard.Hermod.ObjectStorage.Abstractions.Models;

/// <summary>对象存储容器的安全信息；区域用于选择容器自己的服务地址。</summary>
public sealed record ObjectStorageBucket(string Name, string Region, string StorageClass = "Standard")
{
    /// <summary>服务端的仓库 ACL；空值表示该连接器没有提供这种权限模式。</summary>
    public ObjectStorageBucketAccessMode? AccessMode { get; init; }
}
