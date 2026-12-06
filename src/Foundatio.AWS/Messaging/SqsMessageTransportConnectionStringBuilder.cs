using System;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// Parses <see cref="SqsMessageTransportOptions.ConnectionString"/>. Accepts the options of
/// <see cref="Foundatio.Storage.S3FileStorageConnectionStringBuilder"/> too and ignores them, so an app can use one AWS
/// connection string, such as the one Aspire gives an AWS emulator with a bucket, for its file storage and its messaging.
/// </summary>
internal class SqsMessageTransportConnectionStringBuilder : AmazonConnectionStringBuilder
{
    private static readonly string[] StorageOptions = ["Bucket", "UseChunkEncoding", "CannedACL", "S3CannedACL"];

    public SqsMessageTransportConnectionStringBuilder()
    {
    }

    public SqsMessageTransportConnectionStringBuilder(string connectionString) : base(connectionString)
    {
    }

    protected override bool ParseItem(string key, string value) =>
        base.ParseItem(key, value) || Array.Exists(StorageOptions, option => String.Equals(option, key, StringComparison.OrdinalIgnoreCase));
}
