using System;
using System.Collections.Generic;
using System.IO;
using SkiaSharp;

namespace AutomaticChiselling
{
    /// <summary>
    /// Visual-hull ("Pixhull") generator from two to six orthographic views.
    /// Slot order is front, back, left, right, top, bottom. Voxel axes are X right,
    /// Y up and front facing +Z. Image pixels use a top-left origin.
    /// </summary>
    internal static class VoxPixHull
    {
        internal const int MaxAxisSize = 256;
        internal const int MinColors = 2;
        internal const int MaxColors = 253;
        internal const int AlphaThreshold = 128;

        private const int MaxSourcePixels = 16 * 1024 * 1024;
        private const int MaxSourceSide = 16384;
        internal const long MaxSourceBytes = 64L * 1024 * 1024;
        // Large source cells use bounded Misra-Gries candidates (colours above total/(limit+1) survive)
        // and an exact second pass over retained colours, keeping sampling memory O(limit).
        private const int MaxExactSampleTally = 4096;
        private const int MaxSampleHeavyHitters = 1024;
        private const int Uncolored = 255;

        private static readonly string[] ViewNames =
            { "front", "back", "left", "right", "top", "bottom" };

        // Face order used when visible faces disagree: +X, -X, +Y, -Y, +Z, -Z.
        private const byte FacePosX = 0;
        private const byte FaceNegX = 1;
        private const byte FacePosY = 2;
        private const byte FaceNegY = 3;
        private const byte FacePosZ = 4;
        private const byte FaceNegZ = 5;

        private sealed class View
        {
            public int PlaneWidth;
            public int PlaneHeight;
            public int[] Rgb;    // -1 = empty, otherwise 0xRRGGBB
            public byte[] Color; // 0 = empty, otherwise palette index 1..253
        }

        internal static GeneratedShape Generate(string[] paths, int width, int height, int depth, int maxColors)
        {
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            if (paths.Length != ViewNames.Length)
                throw new ArgumentException(
                    "Exactly six paths are required: front, back, left, right, top, bottom.", nameof(paths));
            ValidateDimension(width, nameof(width));
            ValidateDimension(height, nameof(height));
            ValidateDimension(depth, nameof(depth));
            if (maxColors < MinColors || maxColors > MaxColors)
                throw new ArgumentOutOfRangeException(nameof(maxColors), maxColors,
                    "maxColors must be between 2 and 253.");

            int supplied = 0;
            for (int i = 0; i < paths.Length; i++)
                if (!string.IsNullOrWhiteSpace(paths[i])) supplied++;
            if (supplied < 2)
                throw new ArgumentException("At least two of the six views are required.", nameof(paths));

            int[] planeWidths = { width, width, depth, depth, width, width };
            int[] planeHeights = { height, height, height, height, depth, depth };
            var views = new View[ViewNames.Length];
            var allColors = new List<int>();

            for (int slot = 0; slot < paths.Length; slot++)
            {
                string path = paths[slot];
                if (string.IsNullOrWhiteSpace(path)) continue;
                int[] rgb = LoadView(path, ViewNames[slot], planeWidths[slot], planeHeights[slot]);
                bool anyVisible = false;
                for (int i = 0; i < rgb.Length; i++)
                {
                    if (rgb[i] < 0) continue;
                    anyVisible = true;
                    allColors.Add(rgb[i]);
                }
                if (!anyVisible)
                    throw new InvalidDataException(
                        $"View '{ViewNames[slot]}' has no visible pixels (alpha >= {AlphaThreshold}) " +
                        $"after fitting {planeWidths[slot]}x{planeHeights[slot]}.");
                views[slot] = new View
                {
                    PlaneWidth = planeWidths[slot],
                    PlaneHeight = planeHeights[slot],
                    Rgb = rgb
                };
            }

            int total = checked(width * height * depth);
            byte[] cells = new byte[total];
            int solid = Intersect(views, width, height, depth, cells);
            if (solid == 0)
                throw new InvalidDataException(
                    "The supplied silhouettes do not intersect: the visual hull is empty.");

            byte[][] palette = PixelArtGenerator.MedianCutPalette(allColors, maxColors);
            var nearestCache = new Dictionary<int, byte>();

            byte NearestColor(int rgb)
            {
                if (nearestCache.TryGetValue(rgb, out byte cached)) return cached;
                int r = (rgb >> 16) & 0xFF;
                int g = (rgb >> 8) & 0xFF;
                int b = rgb & 0xFF;
                byte best = 1;
                int bestDistance = int.MaxValue;
                for (int i = 1; i <= maxColors; i++)
                {
                    byte[] entry = palette[i];
                    if (entry == null) continue;
                    int dr = entry[0] - r;
                    int dg = entry[1] - g;
                    int db = entry[2] - b;
                    int distance = dr * dr + dg * dg + db * db;
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = (byte)i;
                    }
                }
                nearestCache[rgb] = best;
                return best;
            }

            for (int slot = 0; slot < views.Length; slot++)
            {
                View view = views[slot];
                if (view == null) continue;
                int[] rgb = view.Rgb;
                var color = new byte[rgb.Length];
                for (int i = 0; i < rgb.Length; i++)
                    if (rgb[i] >= 0) color[i] = NearestColor(rgb[i]);
                view.Color = color;
                view.Rgb = null;
            }

            var hits = new List<long>(Math.Min(solid, ViewNames.Length * MaxAxisSize * MaxAxisSize));
            var histogram = new int[256];
            for (int slot = 0; slot < views.Length; slot++)
                PaintView(views[slot], slot, cells, width, height, depth, hits, histogram);

            int dominant = 1;
            int dominantVotes = 0;
            for (int i = 1; i < histogram.Length; i++)
            {
                if (histogram[i] > dominantVotes)
                {
                    dominantVotes = histogram[i];
                    dominant = i;
                }
            }

            hits.Sort();
            var queue = new List<int>(Math.Min(solid, ViewNames.Length * MaxAxisSize * MaxAxisSize));
            for (int i = 0; i < hits.Count;)
            {
                int index = (int)(hits[i] >> 16);
                int start = i;
                while (i < hits.Count && (int)(hits[i] >> 16) == index) i++;
                int end = i;

                byte bestColor = 0;
                int bestCount = 0;
                for (int a = start; a < end; a++)
                {
                    byte candidate = (byte)(hits[a] & 0xFF);
                    int count = 0;
                    for (int b = start; b < end; b++)
                        if ((byte)(hits[b] & 0xFF) == candidate) count++;
                    if (count > bestCount)
                    {
                        bestCount = count;
                        bestColor = candidate;
                    }
                }
                cells[index] = bestColor;
                queue.Add(index);
            }
            hits = null;
            nearestCache = null;

            int xStride = height * depth;
            bool IsSurface(int x, int y, int z, int index)
            {
                return x == 0 || x == width - 1 || y == 0 || y == height - 1 ||
                       z == 0 || z == depth - 1 ||
                       cells[index - 1] == 0 || cells[index + 1] == 0 ||
                       cells[index - depth] == 0 || cells[index + depth] == 0 ||
                       cells[index - xStride] == 0 || cells[index + xStride] == 0;
            }

            void Spread(int neighborIndex, int nx, int ny, int nz, byte color)
            {
                if (cells[neighborIndex] != Uncolored) return;
                if (!IsSurface(nx, ny, nz, neighborIndex)) return;
                cells[neighborIndex] = color;
                queue.Add(neighborIndex);
            }

            for (int head = 0; head < queue.Count; head++)
            {
                int index = queue[head];
                byte color = cells[index];
                int z = index % depth;
                int rest = index / depth;
                int y = rest % height;
                int x = rest / height;

                if (x > 0) Spread(index - xStride, x - 1, y, z, color);
                if (x < width - 1) Spread(index + xStride, x + 1, y, z, color);
                if (y > 0) Spread(index - depth, x, y - 1, z, color);
                if (y < height - 1) Spread(index + depth, x, y + 1, z, color);
                if (z > 0) Spread(index - 1, x, y, z - 1, color);
                if (z < depth - 1) Spread(index + 1, x, y, z + 1, color);
            }

            var shape = new GeneratedShape
            {
                Voxels = new byte[width, height, depth],
                Palette = palette
            };
            byte fallback = (byte)dominant;
            int flat = 0;
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    for (int z = 0; z < depth; z++)
                    {
                        byte value = cells[flat++];
                        if (value == Uncolored) value = fallback;
                        shape.Voxels[x, y, z] = value;
                    }
                }
            }
            return shape;
        }

        private static void ValidateDimension(int value, string name)
        {
            if (value < 1 || value > MaxAxisSize)
                throw new ArgumentOutOfRangeException(name, value,
                    $"{name} must be between 1 and {MaxAxisSize}.");
        }

        private static int Intersect(View[] views, int width, int height, int depth, byte[] cells)
        {
            int[] front = views[0]?.Rgb;
            int[] back = views[1]?.Rgb;
            int[] left = views[2]?.Rgb;
            int[] right = views[3]?.Rgb;
            int[] top = views[4]?.Rgb;
            int[] bottom = views[5]?.Rgb;

            int xStride = height * depth;
            int solid = 0;
            for (int x = 0; x < width; x++)
            {
                int backU = width - 1 - x;
                int baseX = x * xStride;
                for (int y = 0; y < height; y++)
                {
                    int rowV = height - 1 - y;
                    int rowWH = rowV * width;
                    if (front != null && front[rowWH + x] < 0) continue;
                    if (back != null && back[rowWH + backU] < 0) continue;
                    int rowDH = rowV * depth;
                    int baseIndex = baseX + y * depth;
                    for (int z = 0; z < depth; z++)
                    {
                        int backZ = depth - 1 - z;
                        if (left != null && left[rowDH + z] < 0) continue;
                        if (right != null && right[rowDH + backZ] < 0) continue;
                        if (top != null && top[z * width + x] < 0) continue;
                        if (bottom != null && bottom[backZ * width + x] < 0) continue;
                        cells[baseIndex + z] = Uncolored;
                        solid++;
                    }
                }
            }
            return solid;
        }

        private static void PaintView(View view, int slot, byte[] cells, int width, int height, int depth,
            List<long> hits, int[] histogram)
        {
            if (view == null) return;
            byte[] color = view.Color;

            switch (slot)
            {
                case 0: // front: (u, v) -> (x=u, y=H-1-v), first hit from +Z
                    for (int v = 0; v < height; v++)
                    {
                        int y = height - 1 - v;
                        int row = v * width;
                        for (int u = 0; u < width; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int index = (u * height + y) * depth + (depth - 1);
                            for (int z = depth - 1; z >= 0; z--, index--)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FacePosZ, c);
                                break;
                            }
                        }
                    }
                    break;

                case 1: // back: (u, v) -> (x=W-1-u, y=H-1-v), first hit from -Z
                    for (int v = 0; v < height; v++)
                    {
                        int y = height - 1 - v;
                        int row = v * width;
                        for (int u = 0; u < width; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int x = width - 1 - u;
                            int index = (x * height + y) * depth;
                            for (int z = 0; z < depth; z++, index++)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FaceNegZ, c);
                                break;
                            }
                        }
                    }
                    break;

                case 2: // left: (u, v) -> (z=u, y=H-1-v), first hit from -X
                    for (int v = 0; v < height; v++)
                    {
                        int y = height - 1 - v;
                        int row = v * depth;
                        for (int u = 0; u < depth; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int index = y * depth + u;
                            for (int x = 0; x < width; x++, index += height * depth)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FaceNegX, c);
                                break;
                            }
                        }
                    }
                    break;

                case 3: // right: (u, v) -> (z=D-1-u, y=H-1-v), first hit from +X
                    for (int v = 0; v < height; v++)
                    {
                        int y = height - 1 - v;
                        int row = v * depth;
                        for (int u = 0; u < depth; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int z = depth - 1 - u;
                            int index = ((width - 1) * height + y) * depth + z;
                            for (int x = width - 1; x >= 0; x--, index -= height * depth)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FacePosX, c);
                                break;
                            }
                        }
                    }
                    break;

                case 4: // top: (u, v) -> (x=u, z=v), first hit from +Y
                    for (int v = 0; v < depth; v++)
                    {
                        int z = v;
                        int row = v * width;
                        for (int u = 0; u < width; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int index = (u * height + (height - 1)) * depth + z;
                            for (int y = height - 1; y >= 0; y--, index -= depth)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FacePosY, c);
                                break;
                            }
                        }
                    }
                    break;

                case 5: // bottom: (u, v) -> (x=u, z=D-1-v), first hit from -Y
                    for (int v = 0; v < depth; v++)
                    {
                        int z = depth - 1 - v;
                        int row = v * width;
                        for (int u = 0; u < width; u++)
                        {
                            byte c = color[row + u];
                            if (c == 0) continue;
                            int index = u * height * depth + z;
                            for (int y = 0; y < height; y++, index += depth)
                            {
                                if (cells[index] == 0) continue;
                                AddHit(hits, histogram, index, FaceNegY, c);
                                break;
                            }
                        }
                    }
                    break;
            }
        }

        private static void AddHit(List<long> hits, int[] histogram, int index, byte face, byte color)
        {
            hits.Add(((long)index << 16) | ((long)face << 8) | color);
            histogram[color]++;
        }

        private static int[] LoadView(string path, string viewName, int targetWidth, int targetHeight)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"View '{viewName}' image was not found: {path}", path);

            long fileLength = new FileInfo(path).Length;
            if (fileLength > MaxSourceBytes)
                throw new InvalidDataException(
                    $"View '{viewName}' image is {fileLength} bytes; the source limit is {MaxSourceBytes} bytes.");

            int sourceWidth;
            int sourceHeight;
            try
            {
                using (var stream = File.OpenRead(path))
                using (var codec = SKCodec.Create(stream))
                {
                    if (codec == null)
                        throw new InvalidDataException(
                            $"View '{viewName}' image format is unsupported or corrupt: {path}");
                    sourceWidth = codec.Info.Width;
                    sourceHeight = codec.Info.Height;
                    if (!IsSourceSizeAllowed(sourceWidth, sourceHeight))
                        throw new InvalidDataException(
                            $"View '{viewName}' image is {sourceWidth}x{sourceHeight}; the source limit is " +
                            $"{MaxSourcePixels} pixels and {MaxSourceSide} px per side.");
                    stream.Position = 0;
                    using (var bitmap = SKBitmap.Decode(stream))
                    {
                        if (bitmap == null)
                            throw new InvalidDataException(
                                $"View '{viewName}' image could not be decoded: {path}");
                        return Sample(bitmap, targetWidth, targetHeight);
                    }
                }
            }
            catch (InvalidDataException) { throw; }
            catch (FileNotFoundException) { throw; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                throw new InvalidDataException($"View '{viewName}' image could not be read: {path}", ex);
            }
        }

        internal static bool IsSourceSizeAllowed(int width, int height)
        {
            return width > 0 && height > 0 &&
                   width <= MaxSourceSide && height <= MaxSourceSide &&
                   (long)width * height <= MaxSourcePixels;
        }

        private static int[] Sample(SKBitmap bitmap, int targetWidth, int targetHeight)
        {
            int sourceWidth = bitmap.Width;
            int sourceHeight = bitmap.Height;
            int[] rgb = new int[targetWidth * targetHeight];
            Array.Fill(rgb, -1);

            // Direct byte reads avoid per-pixel native GetPixel calls on large PNGs.
            // Premultiplied semi-transparent pixels still fall back to GetPixel so
            // unpremultiplied colors stay bit-identical.
            bool fastPixels = false;
            bool premul = false;
            int offsetR = 0, offsetB = 2, rowStride = 0;
            ReadOnlySpan<byte> pixelBytes = default;
            SKColorType colorType = bitmap.ColorType;
            if (colorType == SKColorType.Bgra8888 || colorType == SKColorType.Rgba8888)
            {
                rowStride = bitmap.RowBytes;
                if (rowStride >= sourceWidth * 4)
                {
                    ReadOnlySpan<byte> span = bitmap.GetPixelSpan();
                    if (span.Length >= rowStride * sourceHeight)
                    {
                        pixelBytes = span;
                        fastPixels = true;
                        premul = bitmap.AlphaType == SKAlphaType.Premul;
                        if (colorType == SKColorType.Bgra8888) { offsetR = 2; offsetB = 0; }
                    }
                }
            }
            int ReadKey(ReadOnlySpan<byte> pixels, int x, int y)
            {
                if (fastPixels)
                {
                    int offset = y * rowStride + x * 4;
                    int alpha = pixels[offset + 3];
                    if (alpha < AlphaThreshold) return -1;
                    if (premul && alpha < 255)
                    {
                        SKColor c = bitmap.GetPixel(x, y);
                        if (c.Alpha < AlphaThreshold) return -1;
                        return (c.Red << 16) | (c.Green << 8) | c.Blue;
                    }
                    return (pixels[offset + offsetR] << 16)
                           | (pixels[offset + 1] << 8)
                           | pixels[offset + offsetB];
                }
                SKColor slow = bitmap.GetPixel(x, y);
                if (slow.Alpha < AlphaThreshold) return -1;
                return (slow.Red << 16) | (slow.Green << 8) | slow.Blue;
            }

            if (sourceWidth == targetWidth && sourceHeight == targetHeight)
            {
                for (int v = 0; v < targetHeight; v++)
                {
                    int row = v * targetWidth;
                    for (int u = 0; u < targetWidth; u++)
                    {
                        int key = ReadKey(pixelBytes, u, v);
                        if (key < 0) continue;
                        rgb[row + u] = key;
                    }
                }
                return rgb;
            }

            // Exact rational contain-fit mapping avoids floating-point boundary drift (e.g. 14 -> 18).
            long widthComparison = (long)targetWidth * sourceHeight;
            long heightComparison = (long)targetHeight * sourceWidth;
            long scaleNumerator;
            long scaleDenominator;
            if (widthComparison <= heightComparison)
            {
                scaleNumerator = targetWidth;
                scaleDenominator = sourceWidth;
            }
            else
            {
                scaleNumerator = targetHeight;
                scaleDenominator = sourceHeight;
            }

            long boundDenominator = 2L * scaleNumerator;
            long offsetXNumerator = (long)targetWidth * scaleDenominator
                                    - (long)sourceWidth * scaleNumerator;
            long offsetYNumerator = (long)targetHeight * scaleDenominator
                                    - (long)sourceHeight * scaleNumerator;
            var tally = new Dictionary<int, int>();
            var candidateSlots = new Dictionary<int, int>();
            var candidateColors = new int[MaxSampleHeavyHitters];
            var candidateCounts = new int[MaxSampleHeavyHitters];

            for (int v = 0; v < targetHeight; v++)
            {
                long sy0 = 2L * scaleDenominator * v - offsetYNumerator;
                long sy1 = 2L * scaleDenominator * (v + 1) - offsetYNumerator;
                if (sy1 <= 0 || sy0 >= (long)sourceHeight * boundDenominator) continue;
                int iy0 = (int)Math.Max(0L, FloorDiv(sy0, boundDenominator));
                int iy1 = (int)Math.Min((long)sourceHeight, CeilDiv(sy1, boundDenominator));
                if (iy1 <= iy0) continue;
                int row = v * targetWidth;

                for (int u = 0; u < targetWidth; u++)
                {
                    long sx0 = 2L * scaleDenominator * u - offsetXNumerator;
                    long sx1 = 2L * scaleDenominator * (u + 1) - offsetXNumerator;
                    if (sx1 <= 0 || sx0 >= (long)sourceWidth * boundDenominator) continue;
                    int ix0 = (int)Math.Max(0L, FloorDiv(sx0, boundDenominator));
                    int ix1 = (int)Math.Min((long)sourceWidth, CeilDiv(sx1, boundDenominator));
                    if (ix1 <= ix0) continue;

                    int total = (ix1 - ix0) * (iy1 - iy0);
                    bool exactTally = total <= MaxExactSampleTally;
                    if (exactTally)
                    {
                        tally.Clear();
                    }
                    else
                    {
                        candidateSlots.Clear();
                    }
                    int candidateSize = 0;
                    bool evicted = false;
                    int opaque = 0;
                    int firstColor = -1;

                    for (int iy = iy0; iy < iy1; iy++)
                    {
                        for (int ix = ix0; ix < ix1; ix++)
                        {
                            int key = ReadKey(pixelBytes, ix, iy);
                            if (key < 0) continue;
                            opaque++;
                            if (firstColor < 0) firstColor = key;
                            if (exactTally)
                            {
                                tally.TryGetValue(key, out int count);
                                tally[key] = count + 1;
                            }
                            else if (candidateSlots.TryGetValue(key, out int slot))
                            {
                                candidateCounts[slot]++;
                            }
                            else if (candidateSize < MaxSampleHeavyHitters)
                            {
                                candidateColors[candidateSize] = key;
                                candidateCounts[candidateSize] = 1;
                                candidateSlots[key] = candidateSize;
                                candidateSize++;
                            }
                            else
                            {
                                evicted = true;
                                int remaining = 0;
                                for (int i = 0; i < candidateSize; i++)
                                {
                                    int next = candidateCounts[i] - 1;
                                    if (next == 0)
                                    {
                                        candidateSlots.Remove(candidateColors[i]);
                                        continue;
                                    }
                                    candidateCounts[i] = next;
                                    if (remaining != i)
                                    {
                                        candidateColors[remaining] = candidateColors[i];
                                        candidateCounts[remaining] = next;
                                        candidateSlots[candidateColors[remaining]] = remaining;
                                    }
                                    remaining++;
                                }
                                candidateSize = remaining;
                            }
                        }
                    }
                    if (opaque == 0 || opaque * 2 < total) continue;

                    int bestColor;
                    if (exactTally)
                    {
                        bestColor = PickBest(tally);
                    }
                    else if (candidateSize == 0)
                    {
                        bestColor = firstColor;
                    }
                    else
                    {
                        if (evicted)
                        {
                            Array.Clear(candidateCounts, 0, candidateSize);
                            for (int iy = iy0; iy < iy1; iy++)
                            {
                                for (int ix = ix0; ix < ix1; ix++)
                                {
                                    int key = ReadKey(pixelBytes, ix, iy);
                                    if (key < 0) continue;
                                    if (candidateSlots.TryGetValue(key, out int slot))
                                        candidateCounts[slot]++;
                                }
                            }
                        }
                        bestColor = PickBestCandidates(candidateColors, candidateCounts, candidateSize, firstColor);
                    }
                    rgb[row + u] = bestColor;
                }
            }
            return rgb;
        }

        private static int PickBest(Dictionary<int, int> tally)
        {
            int bestColor = 0;
            int bestCount = 0;
            foreach (var pair in tally)
            {
                if (pair.Value > bestCount || (pair.Value == bestCount && pair.Key < bestColor))
                {
                    bestCount = pair.Value;
                    bestColor = pair.Key;
                }
            }
            return bestColor;
        }

        private static int PickBestCandidates(int[] colors, int[] counts, int size, int fallback)
        {
            int bestColor = fallback;
            int bestCount = 0;
            for (int i = 0; i < size; i++)
            {
                int count = counts[i];
                if (count > bestCount || (count == bestCount && colors[i] < bestColor))
                {
                    bestCount = count;
                    bestColor = colors[i];
                }
            }
            return bestColor;
        }

        private static long FloorDiv(long value, long divisor)
        {
            long quotient = value / divisor;
            if (value % divisor < 0) quotient--;
            return quotient;
        }

        private static long CeilDiv(long value, long divisor)
        {
            long quotient = value / divisor;
            if (value % divisor > 0) quotient++;
            return quotient;
        }
    }
}
