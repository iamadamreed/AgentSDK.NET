using Microsoft.IO;

namespace AgentSdk.Nats.Storage;

internal static class NatsRecyclableStreams
{
    public static RecyclableMemoryStreamManager Manager { get; } = new(
        new RecyclableMemoryStreamManager.Options
        {
            BlockSize = 32 * 1024,
            LargeBufferMultiple = 64 * 1024,
            MaximumBufferSize = 32 * 1024 * 1024,
            UseExponentialLargeBuffer = true,
            MaximumSmallPoolFreeBytes = 8 * 1024 * 1024,
            MaximumLargePoolFreeBytes = 32 * 1024 * 1024,
            GenerateCallStacks = false,
            AggressiveBufferReturn = false,
            ThrowExceptionOnToArray = true,
        });

    public static RecyclableMemoryStream GetStream(string tag) => Manager.GetStream(tag);
}
