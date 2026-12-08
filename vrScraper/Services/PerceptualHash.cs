using System.Numerics;
using SkiaSharp;

namespace vrScraper.Services
{
  /// <summary>
  /// pHash: image -> 32x32 grayscale -> 2D DCT -> lowest 8x8 frequencies -> 64 bits (above/below median).
  /// Robust against scaling, JPEG recompression, small colour/brightness changes and watermarks.
  /// Similar images have a small Hamming distance (number of differing bits).
  /// </summary>
  public static class PerceptualHash
  {
    private const int Size = 32;
    private const int LowFreq = 8;

    // Vorberechnete DCT-Kosinustabelle: Cos[u, x] = cos((2x+1) u pi / 2N)
    private static readonly double[,] Cos = BuildCosTable();

    private static double[,] BuildCosTable()
    {
      var table = new double[LowFreq, Size];
      for (var u = 0; u < LowFreq; u++)
        for (var x = 0; x < Size; x++)
          table[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2 * Size));
      return table;
    }

    /// <summary>
    /// Computes the hash of an encoded image (JPEG/PNG/...). For side-by-side VR frames (width &gt;= 1.5 x height)
    /// only the left eye is used, so different stereo layouts of the same video still match.
    /// Returns null if the image cannot be decoded.
    /// </summary>
    public static long? Compute(byte[] encodedImage)
    {
      if (encodedImage == null || encodedImage.Length == 0)
        return null;

      SKBitmap? decoded;
      try
      {
        // Wirft bei unbekanntem Format (z. B. HTML-Fehlerseite mit Status 200) statt null zu liefern
        decoded = SKBitmap.Decode(encodedImage);
      }
      catch (ArgumentException)
      {
        return null;
      }

      using var bitmap = decoded;
      if (bitmap == null || bitmap.Width < 8 || bitmap.Height < 8)
        return null;

      var cropWidth = bitmap.Width >= bitmap.Height * 1.5 ? bitmap.Width / 2 : bitmap.Width;
      using var cropped = new SKBitmap();
      if (!bitmap.ExtractSubset(cropped, new SKRectI(0, 0, cropWidth, bitmap.Height)))
        return null;

      using var small = cropped.Resize(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Opaque),
        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
      if (small == null)
        return null;

      // Graustufen (Luma, Rec. 601)
      var gray = new double[Size, Size];
      for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
        {
          var c = small.GetPixel(x, y);
          gray[y, x] = 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
        }

      // Nur die niedrigsten 8x8 Frequenzen der 2D-DCT werden gebraucht
      var dct = new double[LowFreq * LowFreq];
      for (var v = 0; v < LowFreq; v++)
        for (var u = 0; u < LowFreq; u++)
        {
          double sum = 0;
          for (var y = 0; y < Size; y++)
          {
            double row = 0;
            for (var x = 0; x < Size; x++)
              row += gray[y, x] * Cos[u, x];
            sum += row * Cos[v, y];
          }
          dct[v * LowFreq + u] = sum;
        }

      // Median ohne den Gleichanteil (Gesamthelligkeit) bilden
      var median = dct.Skip(1).OrderBy(d => d).ElementAt((dct.Length - 1) / 2);

      ulong hash = 0;
      for (var i = 1; i < dct.Length; i++)
        if (dct[i] > median)
          hash |= 1UL << i;

      return unchecked((long)hash);
    }

    public static int Distance(long a, long b) => BitOperations.PopCount(unchecked((ulong)(a ^ b)));
  }
}
