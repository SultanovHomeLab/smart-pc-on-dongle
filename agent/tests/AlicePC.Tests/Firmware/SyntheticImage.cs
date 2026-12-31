using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AlicePC.Firmware.Image;

/// <summary>
/// Builds synthetic but structurally valid ESP32-S3 images (bootloader/OTA partition table/app
/// descriptor) for offline tests and the mock demo. Not used for real flashing.
/// </summary>
public static class SyntheticImage
{
    public const int OtaPartitionTableSize = 0xC00;

    public static byte[] Bootloader(int size = 0x5160, ushort chipId = 9)
    {
        var b = new byte[size];
        for (var i = 0; i < size; i++) b[i] = (byte)((i * 31 + 7) & 0xFF);
        b[0] = 0xE9;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12, 2), chipId);
        return b;
    }

    public static byte[] PartitionTableOta(ushort chipId = 9)
    {
        var pt = new byte[OtaPartitionTableSize];
        Array.Fill(pt, (byte)0xFF);
        var entries = new (byte Type, byte Subtype, int Offset, int Size, string Label)[]
        {
            (1, 0x02, FlashLayout.NvsOffset, FlashLayout.NvsSize, "nvs"),
            (1, 0x01, FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize, "phy_init"),
            (1, 0x00, FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize, "otadata"),
            (0, 0x10, FlashLayout.AppOffset, FlashLayout.AppSlotSize, "ota_0"),
            (0, 0x11, FlashLayout.Ota1Offset, FlashLayout.AppSlotSize, "ota_1"),
        };
        var pos = 0;
        foreach (var e in entries)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pt.AsSpan(pos, 2), 0x50AA);
            pt[pos + 2] = e.Type;
            pt[pos + 3] = e.Subtype;
            BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 4, 4), (uint)e.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 8, 4), (uint)e.Size);
            Array.Clear(pt, pos + 12, 16); // NUL-padded label
            Encoding.ASCII.GetBytes(e.Label, 0, e.Label.Length, pt, pos + 12);
            BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 28, 4), 0);
            pos += 32;
        }

        // Trailing MD5 record (magic 0xEBEB) covering the entries above.
        var md5 = MD5.HashData(pt.AsSpan(0, pos));
        BinaryPrimitives.WriteUInt16LittleEndian(pt.AsSpan(pos, 2), 0xEBEB);
        pt[pos + 2] = 0xFF;
        pt[pos + 3] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 4, 4), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 8, 4), 0xFFFFFFFF);
        md5.CopyTo(pt.AsSpan(pos + 16, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(pt.AsSpan(pos + 12, 4), 0xFFFFFFFF);
        return pt;
    }

    public static byte[] App(string version = "0.3.0", int payloadSize = 1_400_000, string project = "alice_matter", ushort chipId = 9)
    {
        var app = new byte[payloadSize];
        for (var i = 0; i < app.Length; i++) app[i] = (byte)((i * 131 + 17) & 0xFF);
        app[0] = 0xE9;
        BinaryPrimitives.WriteUInt16LittleEndian(app.AsSpan(12, 2), chipId);
        BinaryPrimitives.WriteUInt32LittleEndian(app.AsSpan(0x20, 4), 0xABCD5432);
        Array.Clear(app, 0x30, 64); // version + project_name are NUL-padded C strings
        Encoding.ASCII.GetBytes(version, 0, version.Length, app, 0x30);
        Encoding.ASCII.GetBytes(project, 0, project.Length, app, 0x50);
        return app;
    }

    public static (FirmwareImage Image, FirmwareManifest Manifest, byte[] Merged) Build(
        string version = "0.3.0", int appPayload = 1_400_000, bool requireOtaLayout = true)
    {
        return FullImageBuilder.Build(Bootloader(), PartitionTableOta(), App(version, appPayload), version,
            new DateTimeOffset(2026, 12, 29, 14, 0, 0, TimeSpan.Zero), "synthetic test image", requireOtaLayout);
    }
}
