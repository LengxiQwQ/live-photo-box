using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LivePhotoBox.Core.Tests.Protocols;

internal static class SyntheticProtocolFixtures
{
    private static readonly byte[] MinimalJpegHeader = [
        0xFF, 0xD8, // SOI
        0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00, // APP0 JFIF
    ];

    private static readonly byte[] MinimalJpegBody = [
        0xFF, 0xDB, 0x00, 0x43, 0x00, // DQT
        0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08, 0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14,
        0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12, 0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A,
        0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20, 0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C,
        0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27, 0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x10, 0x00, 0x10, 0x01, 0x01, 0x11, 0x00, // SOF0 16x16
        0xFF, 0xC4, 0x00, 0x1F, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, // DHT DC0
        0xFF, 0xC4, 0x00, 0x1F, 0x10, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, // DHT AC0
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, // SOS
        0x7F, 0xFF, 0x00, 0x00, // Scan entropy data
        0xFF, 0xD9 // EOI
    ];

    public static byte[] CreateMinimalJpeg()
    {
        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);
        ms.Write(MinimalJpegBody);
        return ms.ToArray();
    }

    public static byte[] CreateJpegWithApp1(byte[] app1Payload)
    {
        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);

        // Write APP1 segment
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1);
        int segLen = app1Payload.Length + 2;
        ms.WriteByte((byte)(segLen >> 8));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(app1Payload);

        ms.Write(MinimalJpegBody);
        return ms.ToArray();
    }

    public static byte[] CreateJpegWithXmp(string xmpContent)
    {
        byte[] xmpHeader = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        byte[] xmpBody = Encoding.UTF8.GetBytes(xmpContent);
        byte[] payload = new byte[xmpHeader.Length + xmpBody.Length];
        Buffer.BlockCopy(xmpHeader, 0, payload, 0, xmpHeader.Length);
        Buffer.BlockCopy(xmpBody, 0, payload, xmpHeader.Length, xmpBody.Length);
        return CreateJpegWithApp1(payload);
    }

    public static byte[] CreateMinimalMp4()
    {
        static byte[] Box(string type, byte[] payload)
        {
            using var ms = new MemoryStream();
            WriteUInt32(ms, checked((uint)(8 + payload.Length)));
            ms.Write(Encoding.ASCII.GetBytes(type));
            ms.Write(payload);
            return ms.ToArray();
        }

        static byte[] FullBox(uint entryCount, byte[] entries)
        {
            using var ms = new MemoryStream();
            WriteUInt32(ms, 0);
            WriteUInt32(ms, entryCount);
            ms.Write(entries);
            return ms.ToArray();
        }

        static void WriteUInt32(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        byte[] ftyp = Box("ftyp", [
            (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0,
            (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
        byte[] sample = [0x00, 0x00, 0x00, 0x01];
        byte[] mdat = Box("mdat", sample);
        byte[] stsd = Box("stsd", FullBox(1, Box("avc1", [])));
        byte[] stts = Box("stts", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1]));
        byte[] stsc = Box("stsc", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1]));
        // first_chunk=1, samples_per_chunk=1, sample_description_index=1.
        stsc = Box("stsc", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1]));
        byte[] stsz = Box("stsz", [0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 1]);
        // ftyp is 20 bytes; the first sample starts after mdat's 8-byte header.
        byte[] stco = Box("stco", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 28]);
        byte[] stbl = Box("stbl", [.. stsd, .. stts, .. stsc, .. stsz, .. stco]);
        byte[] minf = Box("minf", stbl);
        byte[] hdlr = Box("hdlr", [
            0, 0, 0, 0, 0, 0, 0, 0,
            (byte)'v', (byte)'i', (byte)'d', (byte)'e',
            0, 0, 0, 0, 0, 0, 0, 0]);
        byte[] mdia = Box("mdia", [.. hdlr, .. minf]);
        byte[] trak = Box("trak", mdia);
        byte[] moov = Box("moov", trak);
        using var result = new MemoryStream();
        result.Write(ftyp);
        result.Write(mdat);
        result.Write(moov);
        return result.ToArray();
    }

    public static byte[] CreateGoogleV2JpegWithHuaweiFooter(bool includeHuaweiClaim)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        const int footerLength = 60;
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length + footerLength}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        byte[] footer = new byte[footerLength];
        footer[3] = footerLength;
        Encoding.ASCII.GetBytes("free").CopyTo(footer, 4);
        if (includeHuaweiClaim)
        {
            Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
            Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);
        }

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static byte[] CreateHuaweiJpegWithIncompleteGoogleV2Claim()
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        byte[] footer = new byte[60];
        Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
        Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static byte[] CreateHuaweiJpegWithSplitIncompleteGoogleV2Claim()
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        byte[] footer = new byte[60];
        Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
        Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static void CreateGoogleV1Jpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2Jpeg(string outputPath, bool withGainMap = true)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string gainMapItem = withGainMap
            ? $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li>"
            : "";

        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li>{gainMapItem}<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        if (withGainMap) fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoJpeg(string outputPath, bool withVendorTail = false)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyTail = withVendorTail ? [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF] : [];
        int totalMotionItemLength = dummyMp4.Length + dummyTail.Length;

        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\" OpCamera:MotionPhotoPrimaryPresentationTimestampUs=\"123\" OpCamera:MotionPhotoEnable=\"True\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{totalMotionItemLength}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        if (withVendorTail) fs.Write(dummyTail);
    }

    public static void CreateOppoVideoLengthOnlyJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" OpCamera:VideoLength=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongOwnerJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"wrong_vendor\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoItemLengthSmallerThanVideoLength(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"5\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongMotionMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/avi\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongPrimaryMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongGainMapMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoGainMapMissingLengthJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoGainMapZeroLengthJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoUnsupportedVersionJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"99\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoConflictingVersionJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"1\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory><OpCamera:OLivePhotoVersion>2</OpCamera:OLivePhotoVersion></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegMissingMicroVideo(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegDisabledMicroVideo(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"0\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegUnsupportedVersion(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"99\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegConflictingOffset(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"99999\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegStaleInV2(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMissingVersion(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegPrimaryNotFirst(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegDuplicateMotionPhoto(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongMotionMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/avi\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegDuplicateGainMap(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMultipleItemsInSameLi(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"4\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegExtendedXmpShadow(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        const string guid = "1234567890ABCDEF1234567890ABCDEF";
        string directory = "<Container:Directory><rdf:Seq>" +
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li>" +
            $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li>" +
            "</rdf:Seq></Container:Directory>";
        string standardXmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><!--{guid}-->{directory}</rdf:Description></rdf:RDF></x:xmpmeta>";
        string shadowXmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\">{directory}</rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(standardXmp);

        byte[] extHeader = "http://ns.adobe.com/xmp/extension/\0"u8.ToArray();
        byte[] guidBytes = Encoding.ASCII.GetBytes(guid);
        byte[] shadowBytes = Encoding.UTF8.GetBytes(shadowXmp);
        byte[] extPayload = new byte[extHeader.Length + guidBytes.Length + 8 + shadowBytes.Length];
        Buffer.BlockCopy(extHeader, 0, extPayload, 0, extHeader.Length);
        Buffer.BlockCopy(guidBytes, 0, extPayload, extHeader.Length, guidBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extPayload.AsSpan(extHeader.Length + guidBytes.Length, 4), (uint)shadowBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extPayload.AsSpan(extHeader.Length + guidBytes.Length + 4, 4), 0);
        Buffer.BlockCopy(shadowBytes, 0, extPayload, extHeader.Length + guidBytes.Length + 8, shadowBytes.Length);
        int app1Length = checked(extPayload.Length + 2);
        byte[] extApp1 = [0xFF, 0xE1, (byte)(app1Length >> 8), (byte)app1Length, .. extPayload];

        int sos = -1;
        for (int i = 2; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == 0xDA) { sos = i; break; }
        }
        if (sos < 0) throw new InvalidDataException("Synthetic JPEG has no SOS marker.");
        using var fs = File.Create(outputPath);
        fs.Write(jpeg.AsSpan(0, sos));
        fs.Write(extApp1);
        fs.Write(jpeg.AsSpan(sos));
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongGainMapMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMissingPrimaryMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongPrimaryMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegNonzeroPadding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] padding = new byte[16];

        string template = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"{0:D6}\" Item:Padding=\"16\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"" + dummyMp4.Length + "\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";

        byte[] pass1 = CreateJpegWithXmp(string.Format(template, 0));
        byte[] jpeg = CreateJpegWithXmp(string.Format(template, pass1.Length));

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(padding);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMalformedPadding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"invalid_pad\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegUndeclaredGapToMotionPhoto(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] gap = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(gap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegUndeclaredGapToGainMap(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] gap = [0x55, 0x66, 0x77, 0x88];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(gap);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2HeicCandidate(string outputPath)
    {
        using var ms = new MemoryStream();
        byte[] ftypPayload = Encoding.ASCII.GetBytes("mif1\0\0\0\0mif1heic");
        WriteBox(ms, "ftyp", ftypPayload);

        string xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/heic\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] xmpBytes = Encoding.UTF8.GetBytes(xmp);

        using var infeMs = new MemoryStream();
        WriteBe16(infeMs, 1);
        WriteBe16(infeMs, 0);
        infeMs.Write(Encoding.ASCII.GetBytes("mime"));
        infeMs.WriteByte(0);
        infeMs.Write(Encoding.ASCII.GetBytes("application/rdf+xml\0"));
        byte[] infeBytes = BuildFullBox("infe", 2, 0, infeMs.ToArray());

        using var iinfMs = new MemoryStream();
        WriteBe16(iinfMs, 1);
        iinfMs.Write(infeBytes);
        byte[] iinfBytes = BuildFullBox("iinf", 0, 0, iinfMs.ToArray());

        using var hdlrMs = new MemoryStream();
        WriteBe32(hdlrMs, 0);
        hdlrMs.Write(Encoding.ASCII.GetBytes("pict"));
        hdlrMs.Write(new byte[12]);
        hdlrMs.WriteByte(0);
        byte[] hdlrBytes = BuildFullBox("hdlr", 0, 0, hdlrMs.ToArray());

        byte[] ilocDummy = BuildIlocBox(0, (uint)xmpBytes.Length);
        int metaBodyLen = hdlrBytes.Length + iinfBytes.Length + ilocDummy.Length;
        int metaBoxLen = 12 + metaBodyLen;
        uint xmpOffset = (uint)(ms.Length + metaBoxLen);

        byte[] ilocReal = BuildIlocBox(xmpOffset, (uint)xmpBytes.Length);

        using var metaInnerMs = new MemoryStream();
        metaInnerMs.Write(hdlrBytes);
        metaInnerMs.Write(iinfBytes);
        metaInnerMs.Write(ilocReal);

        byte[] metaBytes = BuildFullBox("meta", 0, 0, metaInnerMs.ToArray());
        ms.Write(metaBytes);
        ms.Write(xmpBytes);

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateVivoX300MissingVersionJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoFlags=\"0\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300UnsupportedVersionJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"2\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300NonThreeItemsJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"1\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"1\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300TwoItemJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300WrongMimeJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateAppleCorruptDualJpeg(string outputPath)
    {
        using var mnMs = new MemoryStream();
        mnMs.Write(Encoding.UTF8.GetBytes("Apple iOS\0\0\x01MM"));
        WriteBe16(mnMs, 1);
        WriteBe16(mnMs, 0x0011);
        WriteBe16(mnMs, 2);
        WriteBe32(mnMs, 36);
        WriteBe32(mnMs, 28);
        mnMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB\0"));

        byte[] exifPayload = mnMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1);
        int segLen = app1.Length + 2;
        ms.WriteByte((byte)(segLen >> 8));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(app1);
        // Truncated: no MinimalJpegBody or scan data
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateAppleCorruptDualMov(string outputPath)
    {
        CreateAppleMov(outputPath);
        using var fs = new FileStream(outputPath, FileMode.Append, FileAccess.Write);
        fs.Write([0x01, 0x02, 0x03, 0x04]); // Trailing junk violating exact box consumption
    }

    public static void CreateGoogleV2JpegWithNormalMotionPhotoText(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Camera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" xmlns:Other=\"urn:example:unrelated\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" GCamera:MotionPhoto=\"1\" Camera:MotionPhotoVersion=\"1\" Other:MotionPhoto=\"1\"><dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">A normal note mentioning MotionPhoto and LIVE_ must survive.</rdf:li></rdf:Alt></dc:description><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory><Container:Item Item:Mime=\"video/mp4\" Other:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /><Other:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateWrongNamespaceMotionPhotoJpeg(string outputPath)
    {
        byte[] dummyMp4 = Encoding.UTF8.GetBytes("DUMMY_MP4_WRONG_NAMESPACE_25B");
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:Other=\"urn:example:unrelated\" xmlns:WrongContainer=\"urn:example:container\" xmlns:WrongItem=\"urn:example:item\" Other:MotionPhoto=\"1\"><WrongContainer:Directory><rdf:Seq><rdf:li><WrongContainer:Item WrongItem:Mime=\"video/mp4\" WrongItem:Semantic=\"MotionPhoto\" WrongItem:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></WrongContainer:Directory><dc:description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><rdf:li>MotionPhoto is ordinary text here.</rdf:li></dc:description></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithScopedPrefixRebinding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><note xmlns:GCamera=\"urn:example:unrelated\" GCamera:MotionPhoto=\"keep-this\" /><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        xmp = xmp.Replace("<Container:Directory><rdf:Seq>", "<Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li>");
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithCompatibleNamespaces(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:cam=\" https://ns.google.com/photos/1.0/camera/ \" xmlns:dir=\"https://ns.google.com/photos/1.0/container/\" xmlns:item=\"http://ns.google.com/photos/1.0/container/item/\" cam:MotionPhoto=\"1\" cam:MotionPhotoVersion=\"1\"><dir:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><dir:Item item:Mime=\"image/jpeg\" item:Semantic=\"Primary\" item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><dir:Item item:Mime=\"video/mp4\" item:Semantic=\"MotionPhoto\" item:Length=\"{dummyMp4.Length}\" item:Padding=\"0\" /></rdf:li></rdf:Seq></dir:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithCrossDescriptionOwner(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" /><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300Jpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\" VCamera:VMotionPhotoFlags=\"0\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300CorruptedPrimaryJpeg(string outputPath)
    {
        CreateVivoX300Jpeg(outputPath);
        byte[] bytes = File.ReadAllBytes(outputPath);
        int eoi = bytes.AsSpan().IndexOf(new byte[] { 0xFF, 0xD9 });
        if (eoi < 0) throw new InvalidDataException("Synthetic vivo fixture did not contain a primary EOI.");
        bytes[eoi + 1] = 0x00;
        File.WriteAllBytes(outputPath, bytes);
    }

    public static void CreateVivoLegacyDualJpeg(string outputPath)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" /></rdf:RDF></x:xmpmeta>");
        string id = "synthetic-vivo-id";
        byte[] idBytes = Encoding.UTF8.GetBytes(id);
        string jsonStr = "{\"com.android.camera.livephoto\":\"" + id + "\"}";
        byte[] jsonBytes = Encoding.UTF8.GetBytes(jsonStr);

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("vivo"));
        ms.Write(jsonBytes);
        WriteBe32(ms, (uint)jsonBytes.Length);
        ms.Write(Encoding.ASCII.GetBytes("cameralbum!"));
        uint recordLen = (uint)(19 + idBytes.Length);
        WriteBe32(ms, recordLen);
        ms.Write(idBytes);
        ms.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        ms.Write([0x1B, 0x2A, 0x39, 0x48, 0x57, 0x66, 0x75, 0x84, 0x93, 0xA2, 0xB3]);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(ms.ToArray());
    }

    public static void CreateVivoLegacyDualMp4(string outputPath)
    {
        // Keep the media payload structurally valid; the vendor UUID is an
        // additional top-level box, not a substitute for moov/sample tables.
        using var ms = new MemoryStream();
        ms.Write(CreateMinimalMp4());
        byte[] vivoUuid = [
            0x76, 0x69, 0x76, 0x6F, 0x4D, 0x65, 0x64, 0x69,
            0x61, 0x45, 0x78, 0x74, 0x49, 0x6E, 0x66, 0x6F,
            0x7B, 0x22, 0x63, 0x6F, 0x6D, 0x2E, 0x61, 0x6E, 0x64, 0x72, 0x6F, 0x69, 0x64,
            0x2E, 0x63, 0x61, 0x6D, 0x65, 0x72, 0x61, 0x2E, 0x6C, 0x69, 0x76, 0x65, 0x70,
            0x68, 0x6F, 0x74, 0x6F, 0x22, 0x3A, 0x22, 0x73, 0x79, 0x6E, 0x74, 0x68, 0x65,
            0x74, 0x69, 0x63, 0x2D, 0x76, 0x69, 0x76, 0x6F, 0x2D, 0x69, 0x64, 0x22, 0x7D
        ];
        WriteBox(ms, "uuid", vivoUuid);
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateSamsungSefJpeg(string outputPath, bool includeNonLiveTag = true)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>");
        using var ms = new MemoryStream();
        ms.Write(jpeg);

        // SEF Payload 1: MotionPhoto_Data (0x0A30)
        byte[] motionVideo = CreateMinimalMp4();
        byte[] mpDataPayload = [0x00, 0x00, 0x30, 0x0A, 0x10, 0x00, 0x00, 0x00,
            (byte)'M', (byte)'o', (byte)'t', (byte)'i', (byte)'o', (byte)'n', (byte)'P', (byte)'h', (byte)'o', (byte)'t', (byte)'o', (byte)'_', (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            .. motionVideo];
        uint mpDataLen = (uint)mpDataPayload.Length;

        // SEF Payload 2: Non-live DualCam (0x0A01)
        byte[] dualCamPayload = [0x00, 0x00, 0x01, 0x0A, 0x0C, 0x00, 0x00, 0x00,
            (byte)'D', (byte)'u', (byte)'a', (byte)'l', (byte)'C', (byte)'a', (byte)'m', (byte)'_', (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            (byte)'N', (byte)'O', (byte)'N', (byte)'_', (byte)'L', (byte)'I', (byte)'V', (byte)'E', (byte)'_', (byte)'M', (byte)'E', (byte)'T', (byte)'A', (byte)'D', (byte)'A', (byte)'T', (byte)'A'];
        uint dualCamLen = (uint)dualCamPayload.Length;

        ms.Write(mpDataPayload);
        if (includeNonLiveTag)
        {
            ms.Write(dualCamPayload);
        }

        // SEFH
        uint entryCount = includeNonLiveTag ? 2u : 1u;
        ms.Write(Encoding.UTF8.GetBytes("SEFH"));
        WriteLe32(ms, 107); // Version
        WriteLe32(ms, entryCount);

        // Entry 1: 0x0A30
        uint mpOffset = includeNonLiveTag ? (mpDataLen + dualCamLen) : mpDataLen;
        WriteLe16(ms, 0);
        WriteLe16(ms, 0x0A30);
        WriteLe32(ms, mpOffset);
        WriteLe32(ms, mpDataLen);

        // Entry 2: 0x0A01
        if (includeNonLiveTag)
        {
            WriteLe16(ms, 0);
            WriteLe16(ms, 0x0A01);
            WriteLe32(ms, dualCamLen);
            WriteLe32(ms, dualCamLen);
        }

        // Total SEF size + SEFT
        uint totalSefSize = (uint)(12 + entryCount * 12);
        WriteLe32(ms, totalSefSize);
        ms.Write(Encoding.UTF8.GetBytes("SEFT"));

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateSamsungHeic(string outputPath)
    {
        using var ms = new MemoryStream();
        // ftyp box
        WriteBox(ms, "ftyp", Encoding.UTF8.GetBytes("heic\0\0\0\0mif1heic"));

        byte[] pitmBox = BuildPitmBox(1);
        using var infeMs = new MemoryStream();
        WriteBe16(infeMs, 1); // item_id
        WriteBe16(infeMs, 0); // item_protection_index
        infeMs.Write(Encoding.ASCII.GetBytes("mime"));
        infeMs.WriteByte(0); // empty item_name
        infeMs.Write(Encoding.ASCII.GetBytes("image/heic\0"));
        byte[] infeBox = BuildFullBox("infe", 2, 0, infeMs.ToArray());

        using var iinfMs = new MemoryStream();
        WriteBe16(iinfMs, 1); // entry_count
        iinfMs.Write(infeBox);
        byte[] iinfBox = BuildFullBox("iinf", 0, 0, iinfMs.ToArray());

        byte[] dummyImage = Encoding.UTF8.GetBytes("DUMMY_IMAGE_ITEM_DATA");
        byte[] ilocDummy = BuildIlocBox(0, (uint)dummyImage.Length);

        int metaBodyLen = pitmBox.Length + iinfBox.Length + ilocDummy.Length;
        int metaBoxLen = 12 + metaBodyLen;
        uint imageOffset = (uint)(ms.Length + metaBoxLen + 8); // 8 bytes for mdat box header

        byte[] ilocReal = BuildIlocBox(imageOffset, (uint)dummyImage.Length);

        using var metaInnerMs = new MemoryStream();
        metaInnerMs.Write(pitmBox);
        metaInnerMs.Write(iinfBox);
        metaInnerMs.Write(ilocReal);
        byte[] metaBytes = BuildFullBox("meta", 0, 0, metaInnerMs.ToArray());
        ms.Write(metaBytes);

        // Keep the still-image item before the private motion-photo boxes.
        WriteBox(ms, "mdat", dummyImage);

        // mpvd box (Samsung Motion Photo box)
        byte[] motionVideo = CreateMinimalMp4();
        long mpvdStart = ms.Position;
        WriteBox(ms, "mpvd", motionVideo);

        // sefd box with a pointer-style MotionPhoto_Data entry and a valid
        // SEFH/SEFT directory. The pointer is the absolute file offset of
        // the MP4 payload immediately after the mpvd header.
        using var sefd = new MemoryStream();
        sefd.WriteByte(0); sefd.WriteByte(0); // prefix
        WriteLe16(sefd, 0x0A30);
        WriteLe32(sefd, 16);
        sefd.Write(Encoding.ASCII.GetBytes("MotionPhoto_Data"));
        sefd.Write(Encoding.ASCII.GetBytes("mpv2"));
        WriteBe32(sefd, checked((uint)(mpvdStart + 8)));
        WriteBe32(sefd, checked((uint)motionVideo.Length));
        sefd.Write(Encoding.ASCII.GetBytes("SEFH"));
        WriteLe32(sefd, 107);
        WriteLe32(sefd, 1);
        WriteLe16(sefd, 0);
        WriteLe16(sefd, 0x0A30);
        WriteLe32(sefd, 36);
        WriteLe32(sefd, 36);
        WriteLe32(sefd, 24);
        sefd.Write(Encoding.ASCII.GetBytes("SEFT"));
        WriteBox(ms, "sefd", sefd.ToArray());

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateHuaweiJpeg(string outputPath)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>");
        byte[] dummyMp4 = CreateMinimalMp4();
        
        byte[] liveTail = new byte[60];
        // 40 bytes of padding / timestamp
        Encoding.UTF8.GetBytes("0000000000000000000000000000000000000000").CopyTo(liveTail, 0);
        // LIVE_ marker at byte offset 40
        Encoding.UTF8.GetBytes("LIVE_").CopyTo(liveTail, 40);
        // mp4_len + 20 formatted into 15 chars
        string lenStr = (dummyMp4.Length + 20).ToString();
        Encoding.UTF8.GetBytes(lenStr).CopyTo(liveTail, 45);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        fs.Write(liveTail);
    }

    /// <summary>
    /// Huawei Moving Photo JPEG whose ExifIFD contains three consecutive
    /// non-Apple 0x927C MakerNote entries.  Real Huawei/Honor firmware writes
    /// multiple vendor-private MakerNotes; the Inspector must not treat their
    /// count as an Apple ContentIdentifier conflict.
    /// </summary>
    public static void CreateHuaweiJpegWithMultipleVendorMakerNotes(string outputPath)
    {
        byte[] mnAuto = Encoding.UTF8.GetBytes("Auto\0");
        byte[] mnMarker = Encoding.UTF8.GetBytes("##**N4031\0");
        byte[] mnVendor = Encoding.UTF8.GetBytes("HUAWEI\0\0II*\0\0\0\0");

        using var tiffMs = new MemoryStream();
        tiffMs.Write(Encoding.ASCII.GetBytes("MM\0*"));
        WriteBe32(tiffMs, 8);

        WriteBe16(tiffMs, 1);
        WriteBe16(tiffMs, 0x8769);
        WriteBe16(tiffMs, 4);
        WriteBe32(tiffMs, 1);
        uint exifIfdOffset = 8 + 2 + 12 + 4;
        WriteBe32(tiffMs, exifIfdOffset);
        WriteBe32(tiffMs, 0);

        WriteBe16(tiffMs, 3);
        uint payloadBase = exifIfdOffset + 2 + 3u * 12 + 4;

        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnAuto.Length); WriteBe32(tiffMs, payloadBase);
        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnMarker.Length); WriteBe32(tiffMs, payloadBase + (uint)mnAuto.Length);
        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnVendor.Length); WriteBe32(tiffMs, payloadBase + (uint)mnAuto.Length + (uint)mnMarker.Length);
        WriteBe32(tiffMs, 0);

        tiffMs.Write(mnAuto);
        tiffMs.Write(mnMarker);
        tiffMs.Write(mnVendor);

        byte[] exifPayload = tiffMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        byte[] jpeg = CreateJpegWithApp1(app1);
        byte[] dummyMp4 = CreateMinimalMp4();

        byte[] liveTail = new byte[60];
        Encoding.UTF8.GetBytes("0000000000000000000000000000000000000000").CopyTo(liveTail, 0);
        Encoding.UTF8.GetBytes("LIVE_").CopyTo(liveTail, 40);
        string lenStr = (dummyMp4.Length + 20).ToString();
        Encoding.UTF8.GetBytes(lenStr).CopyTo(liveTail, 45);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        fs.Write(liveTail);
    }

    public static void CreateAppleJpeg(string outputPath)
    {
        // MakerNote with tag 0x0011 (Live Photo ContentIdentifier) + non-live tag 0x0001
        using var mnMs = new MemoryStream();
        mnMs.Write(Encoding.UTF8.GetBytes("Apple iOS\0\0\x01MM")); // Signature + BE
        WriteBe16(mnMs, 2); // 2 entries

        // Entry 1: tag 0x0011 (Live Photo)
        WriteBe16(mnMs, 0x0011);
        WriteBe16(mnMs, 2); // ASCII
        WriteBe32(mnMs, 36); // length
        WriteBe32(mnMs, 40); // offset

        // Entry 2: tag 0x0001 (Non-live MakerNote tag e.g. Exposure)
        WriteBe16(mnMs, 0x0001);
        WriteBe16(mnMs, 4); // LONG
        WriteBe32(mnMs, 1);
        WriteBe32(mnMs, 100); // inline value

        // Payload for 0x0011
        mnMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB\0"));

        byte[] makerNote = mnMs.ToArray();
        using var tiffMs = new MemoryStream();
        tiffMs.Write(Encoding.ASCII.GetBytes("MM\0*"));
        WriteBe32(tiffMs, 8); // IFD0 offset
        WriteBe16(tiffMs, 1); // IFD0 entry count
        WriteBe16(tiffMs, 0x8769); // ExifIFD pointer
        WriteBe16(tiffMs, 4); // LONG
        WriteBe32(tiffMs, 1);
        WriteBe32(tiffMs, 26); // ExifIFD starts after IFD0
        WriteBe32(tiffMs, 0); // next IFD
        WriteBe16(tiffMs, 1); // ExifIFD entry count
        WriteBe16(tiffMs, 0x927C); // MakerNote
        WriteBe16(tiffMs, 7); // UNDEFINED
        WriteBe32(tiffMs, (uint)makerNote.Length);
        WriteBe32(tiffMs, 44); // MakerNote payload offset
        WriteBe32(tiffMs, 0); // next IFD
        tiffMs.Write(makerNote);

        byte[] exifPayload = tiffMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        byte[] jpeg = CreateJpegWithApp1(app1);
        File.WriteAllBytes(outputPath, jpeg);
    }

    public static void CreateAppleJpegWithShadowMakerNote(string outputPath)
    {
        CreateAppleJpeg(outputPath);
        byte[] original = File.ReadAllBytes(outputPath);
        AppleJpegMakerNoteLayout layout = ReadAppleJpegMakerNoteLayout(original);
        int insertAt = checked(layout.MakerNoteEntryOffset + 12);
        if (insertAt > layout.MakerNotePayloadOffset)
            throw new InvalidDataException("Synthetic Apple ExifIFD entry overlaps its MakerNote payload.");

        byte[] shadowed = new byte[checked(original.Length + 12)];
        Buffer.BlockCopy(original, 0, shadowed, 0, insertAt);
        Buffer.BlockCopy(original, insertAt, shadowed, insertAt + 12, original.Length - insertAt);

        // Duplicate the actual 12-byte 0x927C entry, then point both owners
        // at the MakerNote payload shifted by the inserted directory entry.
        Buffer.BlockCopy(original, layout.MakerNoteEntryOffset, shadowed, insertAt, 12);
        BinaryPrimitives.WriteUInt16BigEndian(shadowed.AsSpan(layout.ExifEntryCountOffset, 2), 2);
        uint shiftedMakerNoteOffset = checked(layout.MakerNoteValueOffset + 12);
        BinaryPrimitives.WriteUInt32BigEndian(shadowed.AsSpan(layout.MakerNoteEntryOffset + 8, 4), shiftedMakerNoteOffset);
        BinaryPrimitives.WriteUInt32BigEndian(shadowed.AsSpan(insertAt + 8, 4), shiftedMakerNoteOffset);
        BinaryPrimitives.WriteUInt16BigEndian(
            shadowed.AsSpan(layout.App1SegmentLengthOffset, 2),
            checked((ushort)(layout.App1SegmentLength + 12)));
        File.WriteAllBytes(outputPath, shadowed);
    }

    private static AppleJpegMakerNoteLayout ReadAppleJpegMakerNoteLayout(byte[] jpeg)
    {
        int app1MarkerOffset = FindExifApp1Marker(jpeg);
        int app1SegmentLengthOffset = checked(app1MarkerOffset + 2);
        ushort app1SegmentLength = ReadFixtureBe16(jpeg, app1SegmentLengthOffset, jpeg.Length);
        int app1SegmentEnd = checked(app1SegmentLengthOffset + app1SegmentLength);
        if (app1SegmentLength < 2 || app1SegmentEnd > jpeg.Length)
            throw new InvalidDataException("Synthetic Apple APP1 segment length is invalid.");

        // APP1 marker + two-byte segment length + six-byte Exif identifier.
        int tiffStartOffset = checked(app1MarkerOffset + 10);
        EnsureFixtureRange(tiffStartOffset, 8, app1SegmentEnd, "TIFF header");
        if (jpeg[tiffStartOffset] != (byte)'M' ||
            jpeg[tiffStartOffset + 1] != (byte)'M' ||
            ReadFixtureBe16(jpeg, tiffStartOffset + 2, app1SegmentEnd) != 42)
            throw new InvalidDataException("Synthetic Apple TIFF header is not big-endian TIFF.");

        uint ifd0RelativeOffset = ReadFixtureBe32(jpeg, tiffStartOffset + 4, app1SegmentEnd);
        int ifd0EntryCountOffset = AddFixtureRelativeOffset(tiffStartOffset, ifd0RelativeOffset, app1SegmentEnd, "IFD0");
        ushort ifd0EntryCount = ReadFixtureBe16(jpeg, ifd0EntryCountOffset, app1SegmentEnd);
        if (ifd0EntryCount != 1)
            throw new InvalidDataException("Synthetic Apple IFD0 must contain exactly one ExifIFD pointer.");

        int ifd0EntryOffset = checked(ifd0EntryCountOffset + 2);
        EnsureFixtureRange(ifd0EntryOffset, 16, app1SegmentEnd, "IFD0 entry and next-IFD pointer");
        if (ReadFixtureBe16(jpeg, ifd0EntryOffset, app1SegmentEnd) != 0x8769 ||
            ReadFixtureBe16(jpeg, ifd0EntryOffset + 2, app1SegmentEnd) != 4 ||
            ReadFixtureBe32(jpeg, ifd0EntryOffset + 4, app1SegmentEnd) != 1)
            throw new InvalidDataException("Synthetic Apple IFD0 does not contain the expected ExifIFD pointer.");

        uint exifIfdRelativeOffset = ReadFixtureBe32(jpeg, ifd0EntryOffset + 8, app1SegmentEnd);
        int exifEntryCountOffset = AddFixtureRelativeOffset(tiffStartOffset, exifIfdRelativeOffset, app1SegmentEnd, "ExifIFD");
        ushort exifEntryCount = ReadFixtureBe16(jpeg, exifEntryCountOffset, app1SegmentEnd);
        if (exifEntryCount != 1)
            throw new InvalidDataException("Synthetic Apple ExifIFD must contain exactly one original MakerNote entry.");

        int makerNoteEntryOffset = checked(exifEntryCountOffset + 2);
        EnsureFixtureRange(makerNoteEntryOffset, 16, app1SegmentEnd, "MakerNote entry and next-IFD pointer");
        if (ReadFixtureBe16(jpeg, makerNoteEntryOffset, app1SegmentEnd) != 0x927C ||
            ReadFixtureBe16(jpeg, makerNoteEntryOffset + 2, app1SegmentEnd) != 7)
            throw new InvalidDataException("Synthetic Apple ExifIFD does not contain the expected 0x927C UNDEFINED entry.");

        uint makerNoteByteCount = ReadFixtureBe32(jpeg, makerNoteEntryOffset + 4, app1SegmentEnd);
        uint makerNoteValueOffset = ReadFixtureBe32(jpeg, makerNoteEntryOffset + 8, app1SegmentEnd);
        int makerNotePayloadOffset = AddFixtureRelativeOffset(tiffStartOffset, makerNoteValueOffset, app1SegmentEnd, "MakerNote payload");
        if (makerNoteByteCount < 14 || makerNoteByteCount > int.MaxValue)
            throw new InvalidDataException("Synthetic Apple MakerNote payload length is invalid.");
        EnsureFixtureRange(makerNotePayloadOffset, checked((int)makerNoteByteCount), app1SegmentEnd, "MakerNote payload");
        if (!jpeg.AsSpan(makerNotePayloadOffset, 14).SequenceEqual(Encoding.ASCII.GetBytes("Apple iOS\0\0\x01MM")))
            throw new InvalidDataException("Synthetic Apple MakerNote signature is missing.");

        return new AppleJpegMakerNoteLayout(
            app1SegmentLengthOffset,
            app1SegmentLength,
            exifEntryCountOffset,
            makerNoteEntryOffset,
            makerNoteValueOffset,
            makerNotePayloadOffset);
    }

    private static int FindExifApp1Marker(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            throw new InvalidDataException("Synthetic Apple JPEG has no SOI marker.");

        int cursor = 2;
        while (cursor < jpeg.Length)
        {
            int markerStart = cursor;
            if (jpeg[cursor] != 0xFF)
                throw new InvalidDataException("Synthetic Apple JPEG marker sequence is malformed.");

            while (cursor < jpeg.Length && jpeg[cursor] == 0xFF)
                cursor++;
            if (cursor >= jpeg.Length)
                break;

            byte marker = jpeg[cursor++];
            if (marker is 0xDA or 0xD9)
                break;
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue;

            ushort segmentLength = ReadFixtureBe16(jpeg, cursor, jpeg.Length);
            if (segmentLength < 2)
                throw new InvalidDataException("Synthetic Apple JPEG segment length is invalid.");
            int segmentEnd = checked(cursor + segmentLength);
            if (segmentEnd > jpeg.Length)
                throw new InvalidDataException("Synthetic Apple JPEG segment extends past the file.");

            int payloadOffset = checked(cursor + 2);
            if (marker == 0xE1 &&
                segmentLength >= 8 &&
                jpeg.AsSpan(payloadOffset, 6).SequenceEqual(Encoding.ASCII.GetBytes("Exif\0\0")))
                return markerStart;

            cursor = segmentEnd;
        }

        throw new InvalidDataException("Synthetic Apple JPEG has no Exif APP1 segment.");
    }

    private static ushort ReadFixtureBe16(byte[] bytes, int offset, int limit)
    {
        EnsureFixtureRange(offset, 2, limit, "16-bit value");
        return BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
    }

    private static uint ReadFixtureBe32(byte[] bytes, int offset, int limit)
    {
        EnsureFixtureRange(offset, 4, limit, "32-bit value");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }

    private static int AddFixtureRelativeOffset(int baseOffset, uint relativeOffset, int limit, string field)
    {
        if (relativeOffset > int.MaxValue)
            throw new InvalidDataException($"Synthetic Apple {field} offset is not representable.");
        long absoluteOffset = (long)baseOffset + relativeOffset;
        if (absoluteOffset < 0 || absoluteOffset > limit)
            throw new InvalidDataException($"Synthetic Apple {field} offset is outside APP1.");
        return (int)absoluteOffset;
    }

    private static void EnsureFixtureRange(int offset, int length, int limit, string field)
    {
        if (offset < 0 || length < 0 || limit < 0 || limit > int.MaxValue ||
            offset > limit - length)
            throw new InvalidDataException($"Synthetic Apple {field} is outside APP1.");
    }

    private sealed record AppleJpegMakerNoteLayout(
        int App1SegmentLengthOffset,
        ushort App1SegmentLength,
        int ExifEntryCountOffset,
        int MakerNoteEntryOffset,
        uint MakerNoteValueOffset,
        int MakerNotePayloadOffset);

    public static void CreateAppleMov(string outputPath)
    {
        using var ms = new MemoryStream();
        // ftyp box
        WriteBox(ms, "ftyp", Encoding.UTF8.GetBytes("qt  \0\0\0\0qt  "));

        // moov box with meta, keys, and ilst
        using (var moovMs = new MemoryStream())
        {
            byte[] mvhdPayload = new byte[100];
            mvhdPayload[14] = 0x03; mvhdPayload[15] = 0xE8; // timescale = 1000
            mvhdPayload[18] = 0x03; mvhdPayload[19] = 0xE8; // duration = 1000
            mvhdPayload[21] = 1; // rate = 1.0
            mvhdPayload[24] = 1; // volume = 1.0
            mvhdPayload[37] = 1; // matrix
            mvhdPayload[53] = 1; // matrix
            mvhdPayload[68] = 0x40; // matrix
            mvhdPayload[99] = 3; // next track id = 3
            WriteBox(moovMs, "mvhd", mvhdPayload);

            using (var metaMs = new MemoryStream())
            {
                // hdlr box
                WriteBox(metaMs, "hdlr", Encoding.UTF8.GetBytes("\0\0\0\0\0\0\0\0mdirappl\0\0\0\0\0\0\0\0\0"));
                
                // keys box
                byte[] keysPayload;
                using (var keysMs = new MemoryStream())
                {
                    WriteBe32(keysMs, 0); // version/flags
                    WriteBe32(keysMs, 1); // 1 key
                    byte[] keyVal = Encoding.UTF8.GetBytes("com.apple.quicktime.content.identifier");
                    WriteBe32(keysMs, (uint)(keyVal.Length + 8));
                    keysMs.Write(Encoding.UTF8.GetBytes("mdta"));
                    keysMs.Write(keyVal);
                    keysPayload = keysMs.ToArray();
                }
                WriteBox(metaMs, "keys", keysPayload);

                // ilst box with 1-based index 1
                byte[] ilstPayload;
                using (var ilstMs = new MemoryStream())
                {
                    using (var item1Ms = new MemoryStream())
                    {
                        using (var dataMs = new MemoryStream())
                        {
                            WriteBe32(dataMs, 1); // type 1 = UTF8
                            WriteBe32(dataMs, 0); // locale
                            dataMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB"));
                            WriteBox(item1Ms, "data", dataMs.ToArray());
                        }
                        WriteBe32(ilstMs, (uint)(item1Ms.Length + 8));
                        WriteBe32(ilstMs, 1); // 1-based index 1
                        item1Ms.Position = 0;
                        item1Ms.CopyTo(ilstMs);
                    }
                    ilstPayload = ilstMs.ToArray();
                }
                WriteBox(metaMs, "ilst", ilstPayload);

                WriteBox(moovMs, "meta", metaMs.ToArray());
            }

            byte[] BoxBytes(string type, byte[] payload)
            {
                using var box = new MemoryStream();
                WriteBox(box, type, payload);
                return box.ToArray();
            }
            byte[] BoxBytesWithCode(uint typeCode, byte[] payload)
            {
                using var box = new MemoryStream();
                WriteBe32(box, (uint)(payload.Length + 8));
                WriteBe32(box, typeCode);
                box.Write(payload);
                return box.ToArray();
            }

            // Keyed metadata atom sample (size: 12, type: 1, payload: 4-byte int 1)
            byte[] metaSample = [0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1];
            byte[] videoSample = [0, 0, 0, 0];

            byte[] BuildMetadataTrak(uint chunkOffset, uint sampleLength)
            {
                using var mebxEntry = new MemoryStream();
                mebxEntry.Write([0, 0, 0, 0, 0, 0, 0, 1]); // 6 reserved zero bytes + data reference index 1
                using var keyItem = new MemoryStream();
                using var keydBox = new MemoryStream();
                keydBox.Write(Encoding.UTF8.GetBytes("mdta"));
                keydBox.Write(Encoding.UTF8.GetBytes("com.apple.quicktime.live-photo-info"));
                WriteBox(keyItem, "keyd", keydBox.ToArray());
                byte[] keysBox = BoxBytes("keys", BoxBytesWithCode(1, keyItem.ToArray()));
                mebxEntry.Write(keysBox);

                using var stsd = new MemoryStream();
                WriteBe32(stsd, 0); WriteBe32(stsd, 1);
                WriteBox(stsd, "mebx", mebxEntry.ToArray());

                using var stsz = new MemoryStream();
                WriteBe32(stsz, 0); WriteBe32(stsz, sampleLength); WriteBe32(stsz, 1);

                using var stts = new MemoryStream();
                WriteBe32(stts, 0); WriteBe32(stts, 1); WriteBe32(stts, 1); WriteBe32(stts, 1);

                using var stsc = new MemoryStream();
                WriteBe32(stsc, 0); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1);

                using var stco = new MemoryStream();
                WriteBe32(stco, 0); WriteBe32(stco, 1); WriteBe32(stco, chunkOffset);

                using var stbl = new MemoryStream();
                WriteBox(stbl, "stsd", stsd.ToArray());
                WriteBox(stbl, "stsz", stsz.ToArray());
                WriteBox(stbl, "stts", stts.ToArray());
                WriteBox(stbl, "stsc", stsc.ToArray());
                WriteBox(stbl, "stco", stco.ToArray());

                byte[] nmhd = BoxBytes("nmhd", [0, 0, 0, 0]);
                using var dref = new MemoryStream();
                WriteBe32(dref, 0); WriteBe32(dref, 1);
                WriteBox(dref, "url ", [0, 0, 0, 1]);
                byte[] dinf = BoxBytes("dinf", BoxBytes("dref", dref.ToArray()));
                byte[] minf = BoxBytes("minf", [.. nmhd, .. dinf, .. BoxBytes("stbl", stbl.ToArray())]);

                byte[] mdhd = BoxBytes("mdhd", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x03, 0xe8, 0, 0, 0, 1, 0, 0, 0, 0]);
                byte[] hdlr = BoxBytes("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, (byte)'m', (byte)'e', (byte)'t', (byte)'a', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                byte[] mdia = BoxBytes("mdia", [.. mdhd, .. hdlr, .. minf]);

                byte[] tkhdBody = new byte[84];
                tkhdBody[15] = 2; // track_id = 2
                byte[] tkhd = BoxBytes("tkhd", tkhdBody);

                return BoxBytes("trak", [.. tkhd, .. mdia]);
            }

            byte[] BuildVideoTrak(uint chunkOffset)
            {
                using var stbl = new MemoryStream();
                using var stsd = new MemoryStream();
                WriteBe32(stsd, 0); WriteBe32(stsd, 1); WriteBox(stsd, "avc1", []);
                WriteBox(stbl, "stsd", stsd.ToArray());
                using var stts = new MemoryStream();
                WriteBe32(stts, 0); WriteBe32(stts, 1); WriteBe32(stts, 1); WriteBe32(stts, 1);
                WriteBox(stbl, "stts", stts.ToArray());
                using var stsc = new MemoryStream();
                WriteBe32(stsc, 0); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1);
                WriteBox(stbl, "stsc", stsc.ToArray());
                using var stsz = new MemoryStream();
                WriteBe32(stsz, 0); WriteBe32(stsz, 4); WriteBe32(stsz, 1);
                WriteBox(stbl, "stsz", stsz.ToArray());
                using var stco = new MemoryStream();
                WriteBe32(stco, 0); WriteBe32(stco, 1); WriteBe32(stco, chunkOffset);
                WriteBox(stbl, "stco", stco.ToArray());

                byte[] stblBox = BoxBytes("stbl", stbl.ToArray());
                byte[] minf = BoxBytes("minf", stblBox);
                byte[] hdlr = BoxBytes("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, (byte)'v', (byte)'i', (byte)'d', (byte)'e', 0, 0, 0, 0, 0, 0, 0, 0]);
                byte[] tkhdBody = new byte[84];
                tkhdBody[15] = 1; // track_id = 1
                byte[] tkhd = BoxBytes("tkhd", tkhdBody);
                return BoxBytes("trak", [.. tkhd, .. BoxBytes("mdia", [.. hdlr, .. minf])]);
            }

            byte[] dummyVideoTrak = BuildVideoTrak(0);
            byte[] dummyMetaTrak = BuildMetadataTrak(0, (uint)metaSample.Length);
            uint moovSize = checked((uint)(8 + moovMs.Length + dummyVideoTrak.Length + dummyMetaTrak.Length));
            uint mdatPayloadOffset = checked(20 + moovSize + 8);
            uint videoChunkOffset = mdatPayloadOffset;
            uint metaChunkOffset = mdatPayloadOffset + (uint)videoSample.Length;

            byte[] videoTrak = BuildVideoTrak(videoChunkOffset);
            byte[] metaTrak = BuildMetadataTrak(metaChunkOffset, (uint)metaSample.Length);
            moovMs.Write(videoTrak);
            moovMs.Write(metaTrak);

            WriteBox(ms, "moov", moovMs.ToArray());
        }

        // mdat box
        WriteBox(ms, "mdat", [0, 0, 0, 0, .. new byte[] { 0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1 }, .. Encoding.UTF8.GetBytes("DUMMY_APPLE_VIDEO_TRACK")]);
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    private static void WriteBox(Stream s, string type, byte[] payload)
    {
        uint size = (uint)(payload.Length + 8);
        WriteBe32(s, size);
        s.Write(Encoding.UTF8.GetBytes(type));
        s.Write(payload);
    }

    private static void WriteBe16(Stream s, ushort val)
    {
        s.WriteByte((byte)(val >> 8));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteBe32(Stream s, uint val)
    {
        s.WriteByte((byte)(val >> 24));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteLe16(Stream s, ushort val)
    {
        s.WriteByte((byte)(val & 0xFF));
        s.WriteByte((byte)(val >> 8));
    }

    private static void WriteLe32(Stream s, uint val)
    {
        s.WriteByte((byte)(val & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)(val >> 24));
    }

    private static void WriteFullBox(Stream s, string type, byte version, uint flags, byte[] payload)
    {
        uint size = (uint)(payload.Length + 12);
        WriteBe32(s, size);
        s.Write(Encoding.UTF8.GetBytes(type));
        s.WriteByte(version);
        s.WriteByte((byte)((flags >> 16) & 0xFF));
        s.WriteByte((byte)((flags >> 8) & 0xFF));
        s.WriteByte((byte)(flags & 0xFF));
        s.Write(payload);
    }

    private static byte[] BuildFullBox(string type, byte version, uint flags, byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteFullBox(ms, type, version, flags, payload);
        return ms.ToArray();
    }

    private static byte[] BuildIlocBox(uint offset, uint length)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x44); // offset_size = 4, length_size = 4
        ms.WriteByte(0x00); // base_offset_size = 0, index_size = 0
        WriteBe16(ms, 1);   // item_count = 1
        WriteBe16(ms, 1);   // item_id = 1
        WriteBe16(ms, 0);   // data_reference_index = 0
        WriteBe16(ms, 1);   // extent_count = 1
        WriteBe32(ms, offset);
        WriteBe32(ms, length);
        return BuildFullBox("iloc", 0, 0, ms.ToArray());
    }

    private static byte[] BuildPitmBox(ushort primaryItemId)
    {
        using var ms = new MemoryStream();
        WriteBe16(ms, primaryItemId);
        return BuildFullBox("pitm", 0, 0, ms.ToArray());
    }
}
