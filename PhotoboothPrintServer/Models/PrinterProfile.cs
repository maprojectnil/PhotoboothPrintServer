namespace PhotoboothPrintServer.Models;

/// <summary>
/// Konfigurasi cetak untuk satu printer tertentu (Fase 3 - STEP 1).
/// Setiap printer yang terdeteksi di sistem punya PrinterProfile sendiri,
/// disimpan terpisah dan tidak hilang saat user berpindah printer aktif.
/// </summary>
public class PrinterProfile
{
    /// <summary>Nama printer persis seperti terdaftar di Windows (kunci profil).</summary>
    public string PrinterName { get; set; } = string.Empty;

    /// <summary>Nama Paper Size persis seperti yang dilaporkan driver (PaperSize.PaperName).</summary>
    public string PaperSizeName { get; set; } = string.Empty;

    /// <summary>
    /// true = paksa Paper Size memakai dimensi mm EXACT dari Print Size (PrintWidthMm/
    /// PrintHeightMm), dibuat sebagai PaperSize custom langsung di kode (PaperKind.Custom) -
    /// BUKAN memilih entri bernama dari daftar driver (PaperSizeName). Berguna kalau driver
    /// cuma melaporkan ukuran yang dibulatkan (mis. Paper Size driver "10 x 15 cm" = 100x150mm,
    /// padahal kertas fisik 4R yang sebenarnya dipakai adalah 102x152mm).
    /// PERINGATAN: tidak semua driver printer menerima PaperSize custom yang tidak terdaftar di
    /// driver itu sendiri. Kalau printer menolak/mengabaikan nilai ini, definisikan Custom Paper
    /// Size yang sama juga di level driver Windows (Printer Properties &gt; Advanced &gt; Custom
    /// Paper Size) supaya driver benar-benar mengenalinya.
    /// Default false supaya profil lama (JSON tanpa field ini) tetap berperilaku persis seperti
    /// sebelumnya - tidak ada perubahan hasil cetak untuk profil existing.
    /// </summary>
    public bool UseExactPaperSizeMm { get; set; } = false;

    public PrintQualityLevel PrintQuality { get; set; } = PrintQualityLevel.High;

    /// <summary>
    /// Best-effort: menghilangkan margin cetak agar mendekati full-bleed.
    /// Hasil akhir tetap tergantung dukungan driver/paper size terhadap borderless.
    /// </summary>
    public bool Borderless { get; set; } = false;

    /// <summary>true = Color, false = Monochrome. Hanya diterapkan jika printer mendukung warna.</summary>
    public bool ColorMode { get; set; } = true;

    /// <summary>
    /// Paper Type / Media Type (mis. Glossy Photo Paper, Matte, Plain Paper) - id numerik
    /// mentah driver dari PrinterMediaType.Id (lihat NativePrintingInterop.EnumerateMediaTypes).
    /// -1 = "Driver Default" (tidak di-override, perilaku lama/backward compatible untuk
    /// profil yang tersimpan sebelum fitur ini ada).
    /// </summary>
    public int MediaTypeId { get; set; } = -1;

    /// <summary>Nama tampilan Paper Type yang dipilih (untuk log/UI). Kosong jika Driver Default.</summary>
    public string MediaTypeName { get; set; } = string.Empty;

    /// <summary>true = Landscape, false = Portrait.</summary>
    public bool Landscape { get; set; } = false;

    /// <summary>
    /// true = orientasi ditentukan otomatis per foto berdasarkan aspect ratio gambar saat
    /// dicetak (lebar &gt; tinggi -&gt; Landscape, selain itu Portrait) - lihat
    /// ImagePrintService.ResolveLandscape. Saat true, nilai <see cref="Landscape"/> di atas
    /// diabaikan untuk keperluan print (tetap tersimpan sebagai preferensi manual terakhir
    /// kalau user beralih balik dari Auto). Default false supaya profil lama (JSON tanpa
    /// field ini) tetap berperilaku PERSIS seperti sebelumnya - manual Portrait/Landscape
    /// lewat <see cref="Landscape"/>, tidak ada perubahan hasil cetak untuk profil existing.
    /// </summary>
    public bool OrientationAuto { get; set; } = false;

    // ===================== Physical Print Size (perbaikan printing) =====================

    /// <summary>
    /// Nama preset Print Size (3R/4R/5R/6R/A4/A5/Custom) - lihat PrintSizeProfile.Presets.
    /// Kosong = belum pernah diset user. Ini BEDA dengan PaperSizeName: Paper Size adalah
    /// kertas fisik di printer, Print Size adalah ukuran gambar yang ingin dicetak di atasnya.
    /// </summary>
    public string PrintSizeName { get; set; } = string.Empty;

    /// <summary>
    /// Lebar target cetak fisik dalam milimeter (orientasi Portrait profil ini).
    /// Sumber kebenaran untuk ScalingMode.ActualSize - BUKAN diturunkan dari pixel gambar
    /// atau dari Paper Size. 0 berarti belum diset (lihat PrintSizeName).
    /// </summary>
    public double PrintWidthMm { get; set; }

    /// <summary>Tinggi target cetak fisik dalam milimeter (orientasi Portrait profil ini).</summary>
    public double PrintHeightMm { get; set; }

    /// <summary>
    /// Bagaimana gambar disesuaikan terhadap Print Size / area cetak.
    /// PENTING untuk backward compatibility: default-nya SENGAJA FitToPage (nilai enum 0),
    /// sama seperti behavior lama, supaya profil yang sudah tersimpan sebelum fitur ini
    /// ada (JSON tanpa field "Scaling") otomatis ter-deserialize ke FitToPage - tidak ada
    /// perubahan hasil cetak untuk konfigurasi existing.
    /// </summary>
    public ScalingMode Scaling { get; set; } = ScalingMode.FitToPage;

    /// <summary>Di mana target print ditempatkan pada kertas. Default Center.</summary>
    public PrintPositionMode Position { get; set; } = PrintPositionMode.Center;

    /// <summary>Offset X (mm) dari top-left halaman, hanya dipakai jika Position = Custom.</summary>
    public double CustomOffsetXMm { get; set; }

    /// <summary>Offset Y (mm) dari top-left halaman, hanya dipakai jika Position = Custom.</summary>
    public double CustomOffsetYMm { get; set; }

    // ===================== Kalibrasi printer (per printer fisik) =====================

    /// <summary>Zoom hasil cetak dalam persen (100 = normal). Dibesarkan/dikecilkan dari titik tengah gambar.</summary>
    public double CalibrationZoomPercent { get; set; } = 100;

    /// <summary>Geser horizontal dalam mm setelah zoom. Positif = ke kanan.</summary>
    public double CalibrationOffsetXMm { get; set; }

    /// <summary>Geser vertikal dalam mm setelah zoom. Positif = ke bawah.</summary>
    public double CalibrationOffsetYMm { get; set; }
}