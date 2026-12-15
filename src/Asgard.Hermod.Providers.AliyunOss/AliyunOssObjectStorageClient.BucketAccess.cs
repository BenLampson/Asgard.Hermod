using Oss = AlibabaCloud.OSS.V2;

namespace Asgard.Hermod.Providers.AliyunOss;

public sealed partial class AliyunOssObjectStorageClient
{
    private static readonly Oss.OperationOptions BucketAccessOptions = new() { ReadWriteTimeout = TimeSpan.FromSeconds(4) };

    /// <inheritdoc />
    public Task<ObjectStorageBucketAccessMode> GetBucketAccessModeAsync(string bucket, CancellationToken cancellationToken) =>
        AliyunOssErrors.ExecuteAsync(async () =>
        {
            AliyunOssEndpoint.ValidateBucket(bucket);
            var result = await client.GetBucketAclAsync(new() { Bucket = bucket }, BucketAccessOptions, cancellationToken)
                .ConfigureAwait(false);
            return result.AccessControlPolicy?.AccessControlList?.Grant switch
            {
                "private" => ObjectStorageBucketAccessMode.Private,
                "public-read" => ObjectStorageBucketAccessMode.PublicRead,
                "public-read-write" => ObjectStorageBucketAccessMode.PublicReadWrite,
                _ => ObjectStorageBucketAccessMode.Unknown,
            };
        }, cancellationToken);
}
