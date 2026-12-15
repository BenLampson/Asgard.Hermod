namespace Asgard.Hermod.ObjectStorage.Abstractions.Models;

/// <summary>仓库级 ACL 的预定义模式。</summary>
public enum ObjectStorageBucketAccessMode
{
    Unknown,
    Private,
    PublicRead,
    PublicReadWrite,
}
