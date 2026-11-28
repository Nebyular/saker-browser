using System.Security.Cryptography;

namespace SakerBrowser;

internal static class ReviewedExtensionBackends
{
    internal static string Select(string runtimeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDirectory);
        using var input=File.OpenRead(Path.Combine(runtimeDirectory,"WebKit2.dll"));
        // Each entry needs its own native API/layout/source review. The file
        // hash selects a reviewed literal; it never grants admission by itself.
        // Native tuple admission and both feature-specific pins still recheck it.
        return Convert.ToHexStringLower(SHA256.HashData(input)) switch {
            "70e8e3455fe7154111ae7ccaacf73253c5972811546bd6c3e302fb92a9b373c5" => "70e8e3455fe7154111ae7ccaacf73253c5972811546bd6c3e302fb92a9b373c5",
            "4eeddd599f347cb7d03b577a486198c87cffe87216f6ece104e8850d24a0c46b" => "4eeddd599f347cb7d03b577a486198c87cffe87216f6ece104e8850d24a0c46b",
            "7284b9fd7b9c97dd53802c8da76947d0c5979aa116f2e3f8348cc93a4af37c52" => "7284b9fd7b9c97dd53802c8da76947d0c5979aa116f2e3f8348cc93a4af37c52",
            "61439da27874d912a79505298134cfe458d656140392c6357223c1d6dfed2599" => "61439da27874d912a79505298134cfe458d656140392c6357223c1d6dfed2599",
            "7a16fc0320a7cc83296721b2fb055483131197b734bcd8dea6d7896527484b7b" => "7a16fc0320a7cc83296721b2fb055483131197b734bcd8dea6d7896527484b7b",
            "22704a9cad3efdb6d667f063de634678754cdee5117df0af3c73e4e2c2e0b9a6" => "22704a9cad3efdb6d667f063de634678754cdee5117df0af3c73e4e2c2e0b9a6",
            // Authenticated content V1 (24-byte client); existing private-frame
            // layouts/exports retained. Admission still binds the full tuple.
            "d3cbc88bd200818f1cfecf8bb44d740c3d07adc2d98903c144f8797dc4b6d2fa" => "d3cbc88bd200818f1cfecf8bb44d740c3d07adc2d98903c144f8797dc4b6d2fa",
            // Final file broker and UI Document/cache lifetime cohort. Existing
            // 56/48-byte descriptors and the 24-byte content client are retained.
            "8e138c33ae14103b7e0a3cd6d5caa89597265c75c6275e9e7aa10272bfbaee44" => "8e138c33ae14103b7e0a3cd6d5caa89597265c75c6275e9e7aa10272bfbaee44",
            // Cached-Document restoration joins the retained UI snapshot. The
            // same 1779 exports, layouts and imports were verified after link.
            "152af2270f552dd4e28779eb171df441d225bcfad60ead3bc5db965ba968f4f5" => "152af2270f552dd4e28779eb171df441d225bcfad60ead3bc5db965ba968f4f5",
            "a6aef6ff902ca125bd9ab9a100ed65772ba61fbc39d516642751d51860719c7e" => "a6aef6ff902ca125bd9ab9a100ed65772ba61fbc39d516642751d51860719c7e",
            "a11a58bd7d08396edb959c7e175944f4aa83cb5a9d9646ffaa168a5f1cdfa75a" => "a11a58bd7d08396edb959c7e175944f4aa83cb5a9d9646ffaa168a5f1cdfa75a",
            "ea97bd87785b2e791f9db4fefe319b6b28243f8559411127a86a469daddac19b" => "ea97bd87785b2e791f9db4fefe319b6b28243f8559411127a86a469daddac19b",
            "197ff033b700c73923ceefd199c032ca465a04de7b1ca996c74aee5911d887ea" => "197ff033b700c73923ceefd199c032ca465a04de7b1ca996c74aee5911d887ea",
            "b0cd6f23db552cfb64812cf282d143a737ae2c51154a1e76c1b73d29c876a2d7" => "b0cd6f23db552cfb64812cf282d143a737ae2c51154a1e76c1b73d29c876a2d7",
            "63e6b6422111974a44024a7bfbe453647172a59250ad80d46af36edc85768ba2" => "63e6b6422111974a44024a7bfbe453647172a59250ad80d46af36edc85768ba2",
            "7e2c4c54afe7e2ff761783c5e8a44e73e19190da9eb6715a39beb91f253c024f" => "7e2c4c54afe7e2ff761783c5e8a44e73e19190da9eb6715a39beb91f253c024f",
            "858cbb0b520901eea1a7c58230757262b9a335176a768e785871f795f9bda269" => "858cbb0b520901eea1a7c58230757262b9a335176a768e785871f795f9bda269",
            // Carries process-swap resume requests across async loader initialization.
            "d9446ad33279888ee9267ee03c2d015a80b4d8dcd6dc04428cf8f5d220ffb1c4" => "d9446ad33279888ee9267ee03c2d015a80b4d8dcd6dc04428cf8f5d220ffb1c4",
            // Adds the authenticated one-shot provisional-subframe completion route.
            "3490da86c0ac315b46e54e922278bf81c4109efcb6dc73908307ead1b4c0d533" => "3490da86c0ac315b46e54e922278bf81c4109efcb6dc73908307ead1b4c0d533",
            // Windows DOM fullscreen V1 adds two exports with a 24-byte client.
            // Full-pair ABI6155b681 preserves every existing export/layout/import;
            // the authenticated frame/port policies remain the same backend.
            "a63cc5575139c029b1b3f89fee3ba09b529196f9112d01232c6b2f22e6d46b03" => "a63cc5575139c029b1b3f89fee3ba09b529196f9112d01232c6b2f22e6d46b03",
            // Fullscreen response declarations add typed internal policy state.
            // The coherent 140-owner pair preserves public APIs/imports; ABI
            // 887386ff records the internal layout/serialization change explicitly.
            "88ed91b9409ddf7d6367db7959b366d0c87f438e1845e481e5112a9b5a89460a" => "88ed91b9409ddf7d6367db7959b366d0c87f438e1845e481e5112a9b5a89460a",
            // Event-driven WC parent repaint: four private GPU layout consumers
            // rebuilt together. ABI391b624b preserves exports/imports and the
            // inherited policy transport; no new C API or IPC schema is added.
            "b618398f81e29063daff0dbdedaceafd8a74db813aa35836a17678a85b8bc991" => "b618398f81e29063daff0dbdedaceafd8a74db813aa35836a17678a85b8bc991",
            _ => throw new UnauthorizedAccessException("The selected WebKit extension backend has not been reviewed.")
        };
    }
}
