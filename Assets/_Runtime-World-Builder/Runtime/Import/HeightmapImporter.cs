using System;
using System.IO;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Import
{
    /// <summary>Runtime image decoder and persistence for terrain heightmaps.</summary>
    public static class HeightmapImporter
    {
        public static string Folder => Path.Combine(Application.persistentDataPath, "ImportedHeightmaps");

        /// Largest heightmap side kept in memory. Stamps only ever sample up to 1024 px (HeightmapStamp.MaxCacheDim),
        /// so anything bigger just eats GPU memory. An 8K heightmap at full size (~350 MB of VRAM with mips) starves
        /// the terrain's own render textures on smaller GPUs, which renders the terrain black or crashes the player.
        public const int MaxDim = 2048;

        /// Box-filters src down so its longest side is at most maxDim, into a float texture (no precision loss from
        /// averaging), and destroys src. Returns src unchanged (with mips built) if it is already small enough.
        static Texture2D LimitSize(Texture2D src, int maxDim)
        {
            int w = src.width, h = src.height;
            int f = Mathf.CeilToInt(Mathf.Max(w, h) / (float)maxDim);
            if (f <= 1)
            {
                if (src.mipmapCount > 1) return src;
                var withMips = new Texture2D(w, h, src.format, true, true);
                withMips.SetPixels(src.GetPixels());
                withMips.Apply(true, false);
                UnityEngine.Object.Destroy(src);
                return withMips;
            }

            int nw = Mathf.Max(1, w / f), nh = Mathf.Max(1, h / f);
            var outPx = new Color[nw * nh];
            float inv = 1f / (f * f);
            for (int y = 0; y < nh; y++)
            {
                // one strip of f source rows at a time: a full GetPixels() on 8K would allocate ~1 GB
                var strip = src.GetPixels(0, y * f, nw * f, f);
                int sw = nw * f;
                for (int x = 0; x < nw; x++)
                {
                    float sum = 0f;
                    for (int dy = 0; dy < f; dy++)
                    {
                        int row = dy * sw + x * f;
                        for (int dx = 0; dx < f; dx++) sum += strip[row + dx].r;
                    }
                    float v = sum * inv;
                    outPx[y * nw + x] = new Color(v, v, v, 1f);
                }
            }
            UnityEngine.Object.Destroy(src);                         // free the big copy
            var dst = new Texture2D(nw, nh, TextureFormat.RFloat, true, true);
            dst.SetPixels(outPx);
            dst.Apply(true, false);
            return dst;
        }

        /// Blur radius (pixels) used to smooth out the 256 height steps of 8-bit PNG/JPG heightmaps.
        public static int DequantizeRadius = 4;

        /// PNG IHDR bit depth is the byte at offset 24.
        static bool IsPng16(byte[] b) =>
            b.Length > 25 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[24] == 16;

        /// Minimal decoder for non-interlaced 16-bit PNGs (grey, grey+alpha, RGB, RGBA). Returns an R16 texture of the
        /// first channel, or null if the file uses something unsupported (caller falls back to LoadImage).
        static Texture2D DecodePng16(byte[] b)
        {
            try
            {
                int w = ReadBE32(b, 16), h = ReadBE32(b, 20);
                int colorType = b[25], interlace = b[28];
                int channels = colorType switch { 0 => 1, 4 => 2, 2 => 3, 6 => 4, _ => 0 };
                if (channels == 0 || interlace != 0 || w <= 0 || h <= 0) return null;

                // concatenate IDAT chunks
                var idat = new MemoryStream();
                int pos = 8;
                while (pos + 8 <= b.Length)
                {
                    int len = ReadBE32(b, pos);
                    string type = System.Text.Encoding.ASCII.GetString(b, pos + 4, 4);
                    if (type == "IDAT") idat.Write(b, pos + 8, len);
                    else if (type == "IEND") break;
                    pos += 12 + len;
                }

                int bpp = channels * 2, stride = w * bpp;
                var raw = new byte[(stride + 1) * h];
                idat.Position = 2;                                   // skip zlib header
                using (var z = new System.IO.Compression.DeflateStream(idat, System.IO.Compression.CompressionMode.Decompress))
                {
                    int read = 0, n;
                    while (read < raw.Length && (n = z.Read(raw, read, raw.Length - read)) > 0) read += n;
                    if (read < raw.Length) return null;
                }

                // unfilter in place (scanline = 1 filter byte + stride bytes)
                var prev = new byte[stride];
                var cur = new byte[stride];
                var pixels = new ushort[w * h];
                for (int y = 0; y < h; y++)
                {
                    int o = y * (stride + 1);
                    int filter = raw[o];
                    Buffer.BlockCopy(raw, o + 1, cur, 0, stride);
                    for (int i = 0; i < stride; i++)
                    {
                        int a = i >= bpp ? cur[i - bpp] : 0, up = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                        int v = cur[i];
                        switch (filter)
                        {
                            case 1: v += a; break;
                            case 2: v += up; break;
                            case 3: v += (a + up) >> 1; break;
                            case 4:
                                int pp = a + up - c, pa = Math.Abs(pp - a), pb = Math.Abs(pp - up), pc = Math.Abs(pp - c);
                                v += pa <= pb && pa <= pc ? a : pb <= pc ? up : c; break;
                        }
                        cur[i] = (byte)v;
                    }
                    int row = (h - 1 - y) * w;                       // PNG is top-down, Unity textures bottom-up
                    for (int x = 0; x < w; x++)
                        pixels[row + x] = (ushort)((cur[x * bpp] << 8) | cur[x * bpp + 1]);
                    (prev, cur) = (cur, prev);
                }

                var tex = new Texture2D(w, h, TextureFormat.R16, false, true);
                tex.SetPixelData(pixels, 0);
                tex.Apply(false, false);
                return tex;
            }
            catch (Exception) { return null; }
        }

        static int ReadBE32(byte[] b, int i) => (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];

        /// Converts an 8-bit heightmap to float and runs a few separable box blurs (~ gaussian) so the
        /// quantization steps become smooth slopes. Destroys src.
        static Texture2D Dequantize(Texture2D src, int radius, int passes)
        {
            int w = src.width, h = src.height;
            var px = src.GetPixels();
            var a = new float[w * h];
            var b = new float[w * h];
            for (int i = 0; i < a.Length; i++) a[i] = px[i].r;
            px = null;

            for (int p = 0; p < passes; p++)
            {
                BoxBlur(a, b, w, h, radius, 1, w);    // rows    a -> b
                BoxBlur(b, a, h, w, radius, w, 1);    // columns b -> a
            }

            var outPx = new Color[w * h];
            for (int i = 0; i < a.Length; i++) outPx[i] = new Color(a[i], a[i], a[i], 1f);
            UnityEngine.Object.Destroy(src);
            var dst = new Texture2D(w, h, TextureFormat.RFloat, true, true);
            dst.SetPixels(outPx);
            dst.Apply(true, false);
            return dst;
        }

        /// Running-sum box blur along one axis with clamped edges.
        /// len = samples per line, lines = number of lines, step = stride along a line, lineStride = stride between lines.
        static void BoxBlur(float[] src, float[] dst, int len, int lines, int r, int step, int lineStride)
        {
            float inv = 1f / (2 * r + 1);
            for (int l = 0; l < lines; l++)
            {
                int o = l * lineStride;
                float sum = 0f;
                for (int k = -r; k <= r; k++) sum += src[o + Mathf.Clamp(k, 0, len - 1) * step];
                for (int i = 0; i < len; i++)
                {
                    dst[o + i * step] = sum * inv;
                    sum += src[o + Mathf.Min(i + r + 1, len - 1) * step] - src[o + Mathf.Max(i - r, 0) * step];
                }
            }
        }

        public static Texture2D Load(string path, bool bigEndian, bool flipY, bool keepCopy, out string error)
        {
            error = null;
            Texture2D texture = null;
            bool highPrecision = true;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                { error = "File not found."; return null; }

                string ext = Path.GetExtension(path).ToLowerInvariant();
                string name = Path.GetFileNameWithoutExtension(path);
                byte[] bytes = File.ReadAllBytes(path);

                switch (ext)
                {
                    case ".png":
                    case ".jpg":
                    case ".jpeg":
                        // no mip chain here: the full-size image is only kept long enough to shrink it (see LimitSize)
                        // 16-bit PNGs must be decoded into a 16-bit format or LoadImage truncates them to 8 bits
                        // Unity's LoadImage truncates 16-bit PNGs to 8 bits, so decode those ourselves
                        texture = ext == ".png" && IsPng16(bytes) ? DecodePng16(bytes) : null;
                        highPrecision = texture != null;
                        if (texture == null)
                        {
                            texture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
                            if (!ImageConversion.LoadImage(texture, bytes, false))
                            { UnityEngine.Object.Destroy(texture); error = "Could not decode PNG/JPG image."; return null; }
                        }
                        if (keepCopy) Persist(name + ext, bytes);
                        break;

                    case ".raw":
                    case ".r16":
                        texture = LoadRaw(bytes, bigEndian, flipY, out byte[] normalizedRaw, out error);
                        if (texture == null) return null;
                        if (keepCopy) Persist(name + ".r16", normalizedRaw);
                        break;

                    case ".exr":
#if RWB_ENABLE_TINYEXR
                        texture = LoadExr(path, out error);
                        if (texture == null) return null;
                        if (keepCopy) Persist(name + ext, bytes);
#else
                        error = "EXR decoder is not enabled. Install TinyEXR.NET, then add scripting define RWB_ENABLE_TINYEXR.";
                        return null;
#endif
                        break;

                    default:
                        error = $"Unsupported file type '{ext}'. Choose PNG, JPG, EXR, RAW or R16.";
                        return null;
                }

                texture = LimitSize(texture, MaxDim);
                // 8-bit images only have 256 height levels, which shows up as terraces/steps on the terrain
                if (!highPrecision) texture = Dequantize(texture, DequantizeRadius, 3);
                texture.name = name;
                texture.wrapMode = TextureWrapMode.Clamp;
                return texture;
            }
            catch (Exception ex)
            {
                if (texture != null) UnityEngine.Object.Destroy(texture);
                error = ex.Message;
                return null;
            }
        }

        private static Texture2D LoadRaw(byte[] bytes, bool bigEndian, bool flipY, out byte[] normalizedLittleEndian, out string error)
        {
            normalizedLittleEndian = null;
            error = null;
            int length = bytes.Length;
            int res16 = Mathf.RoundToInt(Mathf.Sqrt(length / 2f));
            int res8 = Mathf.RoundToInt(Mathf.Sqrt(length));
            bool is16;
            int res;
            if (length % 2 == 0 && res16 * res16 * 2 == length) { res = res16; is16 = true; }
            else if (res8 * res8 == length) { res = res8; is16 = false; }
            else { error = $"RAW file ({length} bytes) is not a square 8-bit or 16-bit heightmap."; return null; }

            var pixels = new ushort[res * res];
            for (int y = 0; y < res; y++)
            {
                int dstY = flipY ? res - 1 - y : y;
                for (int x = 0; x < res; x++)
                {
                    int src = y * res + x;
                    ushort value = is16
                        ? (bigEndian ? (ushort)((bytes[src * 2] << 8) | bytes[src * 2 + 1]) : (ushort)(bytes[src * 2] | (bytes[src * 2 + 1] << 8)))
                        : (ushort)(bytes[src] * 257);
                    pixels[dstY * res + x] = value;
                }
            }

            normalizedLittleEndian = new byte[pixels.Length * 2];
            Buffer.BlockCopy(pixels, 0, normalizedLittleEndian, 0, normalizedLittleEndian.Length);
            var tex = new Texture2D(res, res, TextureFormat.R16, true, true);
            tex.SetPixelData(pixels, 0);
            tex.Apply(true, false);
            return tex;
        }

#if RWB_ENABLE_TINYEXR
        private static Texture2D LoadExr(string path, out string error)
        {
            error = null;
            try
            {
                TinyEXR.Exr.LoadFromFile(path, out float[] rgba, out int width, out int height);
                if (rgba == null || width <= 0 || height <= 0 || rgba.Length < width * height * 3)
                { error = "EXR decoder returned invalid pixel data."; return null; }

                // Convert RGB/RGBA float pixels to a single-channel normalized heightmap.
                // The min/max remap makes HDR values usable as a terrain height range.
                int count = width * height;
                var gray = new float[count];
                float min = float.PositiveInfinity;
                float max = float.NegativeInfinity;
                for (int i = 0; i < count; i++)
                {
                    int p = i * (rgba.Length >= count * 4 ? 4 : 3);
                    float r = rgba[p];
                    float g = rgba[p + 1];
                    float b = rgba[p + 2];
                    float v = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
                    gray[i] = v;
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
                float range = max - min;
                if (range <= 0.000001f) { error = "EXR heightmap has no height variation."; return null; }
                for (int i = 0; i < count; i++) gray[i] = Mathf.Clamp01((gray[i] - min) / range);

                var tex = new Texture2D(width, height, TextureFormat.RFloat, true, true);
                tex.SetPixelData(gray, 0);
                tex.Apply(true, false);
                return tex;
            }
            catch (Exception ex) { error = "EXR decode failed: " + ex.Message; return null; }
        }
#endif

        private static void Persist(string fileName, byte[] bytes)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(Path.Combine(Folder, fileName), bytes);
        }

        public static int LoadSaved(SO.HeightMap.HeightmapLibrary library)
        {
            if (library == null || !Directory.Exists(Folder)) return 0;
            int count = 0;
            foreach (string file in Directory.GetFiles(Folder))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".r16" && ext != ".exr") continue;
                string id = Path.GetFileNameWithoutExtension(file);
                if (library.Find(id) != null) continue;
                Texture2D tex = Load(file, false, false, false, out _);
                if (tex == null) continue;
                library.AddRuntime(tex);
                RuntimeWorldBuilder.Runtime.Stamp.HeightmapStamp.Warm(tex);
                count++;
            }
            return count;
        }
    }
}
