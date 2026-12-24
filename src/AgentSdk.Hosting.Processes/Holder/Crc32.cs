namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Pure, zero-dependency IEEE 802.3 CRC-32 checksum calculator (table-driven).
/// </summary>
internal static class Crc32
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[] s_table = BuildTable();

    /// <summary>
    /// Computes the IEEE 802.3 CRC-32 checksum over <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The input bytes.</param>
    /// <returns>The computed 32-bit CRC checksum.</returns>
    internal static uint Compute(ReadOnlySpan<byte> data)
    {
        return Finalize(Update(InitialValue, data));
    }

    /// <summary>
    /// Gets the initial unfinalized CRC-32 state.
    /// </summary>
    internal const uint InitialValue = 0xFFFFFFFFu;

    /// <summary>
    /// Updates an incremental unfinalized CRC-32 state with additional bytes.
    /// </summary>
    /// <param name="crc">Current unfinalized CRC state.</param>
    /// <param name="data">Additional bytes to mix into the checksum.</param>
    /// <returns>Updated unfinalized CRC state.</returns>
    internal static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] table = s_table;
        for (int i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }

        return crc;
    }

    /// <summary>
    /// Finalizes an incremental CRC-32 state into the final checksum value.
    /// </summary>
    /// <param name="crc">Unfinalized CRC state.</param>
    /// <returns>Finalized IEEE 802.3 CRC-32 checksum.</returns>
    internal static uint Finalize(uint crc)
    {
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint entry = i;
            for (int bit = 0; bit < 8; bit++)
            {
                entry = (entry & 1u) != 0 ? (entry >> 1) ^ Polynomial : entry >> 1;
            }

            table[i] = entry;
        }

        return table;
    }
}
