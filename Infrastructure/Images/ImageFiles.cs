namespace VovinamApi.Services;

// Nhận loại ảnh theo nội dung tệp, không tin tên tệp hay kiểu do trình duyệt gửi.
internal static class ImageFiles
{
    internal const string Invalid = "Tệp không phải ảnh JPG, PNG hoặc WebP. Hãy chọn ảnh khác.";
    internal const int HeaderLength = 12;

    // SVG và ảnh tải lên được phục vụ cùng địa chỉ với phần mềm. Mở thẳng tệp thì mã bên trong không được chạy.
    internal static void ProtectUploads(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/uploads")) return;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; sandbox";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    internal static string? Extension(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderLength) return null;
        if (header[..3].SequenceEqual(new byte[] { 0xff, 0xd8, 0xff })) return ".jpg";
        if (header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (header[..4].SequenceEqual("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }

    internal static async Task<string?> ExtensionAsync(IFormFile file)
    {
        await using var source = file.OpenReadStream();
        var header = new byte[HeaderLength];
        var read = await source.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
        return Extension(header.AsSpan(0, read));
    }

    internal static async Task<bool> IsSvgAsync(IFormFile file)
    {
        if (!Path.GetExtension(file.FileName).Equals(".svg", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            await using var source = file.OpenReadStream();
            var settings = new System.Xml.XmlReaderSettings { Async = true, DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null };
            using var reader = System.Xml.XmlReader.Create(source, settings);
            return await reader.MoveToContentAsync() == System.Xml.XmlNodeType.Element && reader.LocalName == "svg";
        }
        catch (System.Xml.XmlException) { return false; }
    }
}
