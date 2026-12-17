using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace PhotoboothPrintServer.Services;

/// <summary>
/// Membuat lembar uji kalibrasi: gambar seukuran kertas cetak dengan bingkai di tepi, tanda silang di
/// tengah, dan skala mm di keempat sisi. Dicetak lewat jalur cetak yang sama dengan foto (profil printer
/// + kalibrasi), jadi hasilnya langsung menunjukkan apakah zoom/geser sudah pas.
/// </summary>
public static class CalibrationSheetService
{
    private const double Dpi = 300.0;
    private const double MmPerInch = 25.4;

    /// <summary>Buat file PNG sementara. Pemanggil bertanggung jawab menghapusnya setelah selesai.</summary>
    public static string CreateSheet(string printerName, double widthMm, double heightMm)
    {
        if (widthMm <= 0 || heightMm <= 0)
        {
            widthMm = 102; // 4R
            heightMm = 152;
        }

        double pxPerMm = Dpi / MmPerInch;
        int w = Math.Max(1, (int)Math.Round(widthMm * pxPerMm));
        int h = Math.Max(1, (int)Math.Round(heightMm * pxPerMm));

        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        bmp.SetResolution((float)Dpi, (float)Dpi);

        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;

            float k = (float)pxPerMm;
            using var thin = new Pen(Color.Black, Math.Max(1f, 0.15f * k));
            using var thick = new Pen(Color.Black, Math.Max(2f, 0.5f * k));
            using var guide = new Pen(Color.FromArgb(150, 150, 150), Math.Max(1f, 0.1f * k)) { DashStyle = DashStyle.Dash };
            using var font = new Font("Segoe UI", 2.4f * k, FontStyle.Regular, GraphicsUnit.Pixel);
            using var bold = new Font("Segoe UI", 3.2f * k, FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Color.Black);

            // Bingkai tepi (garis tebal 0.5 mm tepat di pinggir) - kalau terpotong, terlihat di sisi mana.
            g.DrawRectangle(thick, thick.Width / 2f, thick.Width / 2f, w - thick.Width, h - thick.Width);

            // Bingkai kedua 5 mm ke dalam sebagai acuan margin.
            g.DrawRectangle(guide, 5 * k, 5 * k, w - 10 * k, h - 10 * k);

            // Skala mm di keempat sisi: tick tiap 1 mm (pendek), 5 mm (sedang), 10 mm (panjang + angka).
            // Angka = jarak dari sisi tersebut, jadi mudah dibaca berapa mm yang terpotong / bergeser.
            for (int mm = 1; mm * k < Math.Max(w, h); mm++)
            {
                float len = mm % 10 == 0 ? 4f * k : (mm % 5 == 0 ? 2.5f * k : 1.5f * k);
                float p = mm * k;

                if (p < w - 1)
                {
                    g.DrawLine(thin, p, 0, p, len);          // atas
                    g.DrawLine(thin, w - p, h, w - p, h - len); // bawah
                }
                if (p < h - 1)
                {
                    g.DrawLine(thin, 0, p, len, p);          // kiri
                    g.DrawLine(thin, w, h - p, w - len, h - p); // kanan
                }

                if (mm % 10 == 0)
                {
                    string label = mm.ToString(CultureInfo.InvariantCulture);
                    if (p < w - 6 * k)
                    {
                        g.DrawString(label, font, brush, p - 1.2f * k, 4.6f * k);               // atas
                        g.DrawString(label, font, brush, w - p - 1.2f * k, h - 8f * k);         // bawah
                    }
                    if (p < h - 6 * k)
                    {
                        g.DrawString(label, font, brush, 4.6f * k, p - 1.5f * k);               // kiri
                        g.DrawString(label, font, brush, w - 10f * k, h - p - 1.5f * k);        // kanan
                    }
                }
            }

            // Tanda silang + lingkaran di tengah.
            float cx = w / 2f, cy = h / 2f;
            g.DrawLine(thin, cx - 10 * k, cy, cx + 10 * k, cy);
            g.DrawLine(thin, cx, cy - 10 * k, cx, cy + 10 * k);
            g.DrawEllipse(thin, cx - 10 * k, cy - 10 * k, 20 * k, 20 * k);
            g.DrawEllipse(guide, cx - 20 * k, cy - 20 * k, 40 * k, 40 * k);

            // Keterangan.
            var sf = new StringFormat { Alignment = StringAlignment.Center };
            g.DrawString("PRINTER CALIBRATION", bold, brush, cx, cy + 24 * k, sf);
            g.DrawString(printerName, font, brush, new RectangleF(10 * k, cy + 30 * k, w - 20 * k, 12 * k), sf);
            g.DrawString($"{widthMm:0.#} x {heightMm:0.#} mm", font, brush, cx, cy + 40 * k, sf);
            g.DrawString("Numbers = distance (mm) from that edge", font, brush, cx, cy + 46 * k, sf);
        }

        string path = Path.Combine(Path.GetTempPath(), $"calibration-{Guid.NewGuid():N}.png");
        bmp.Save(path, ImageFormat.Png);
        return path;
    }
}
