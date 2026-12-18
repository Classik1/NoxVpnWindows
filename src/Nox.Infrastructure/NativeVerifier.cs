using System.Security.Cryptography;
using System.Text.Json;
using Nox.Domain;

namespace Nox.Infrastructure;

public static class NativeVerifier
{
    public static string NativeDirectory => Path.Combine(AppContext.BaseDirectory, "native");
    public static async Task VerifyAsync(CancellationToken cancellation)
    {
        using var lease = await AcquireAsync(cancellation);
    }
    public static async Task<IDisposable> AcquireAsync(CancellationToken cancellation)
    {
        var lease = new BinaryLease();
        try
        {
            var assembly = typeof(NativeVerifier).Assembly;
            var resource = assembly.GetManifestResourceNames().SingleOrDefault(n => n.EndsWith(".hashes.json"));
            if (resource is null) throw new NoxException("Ядра не подготовлены. Выполните tools/fetch_native.py и пересоберите приложение.");
            await using var stream = assembly.GetManifestResourceStream(resource)!;
            using var manifest = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
            foreach (var required in new[] { "xray.exe", "sing-box.exe", "wintun.dll", "HiddifyCore.exe", "hiddify-core.dll", "libcronet.dll" })
                if (!manifest.RootElement.GetProperty("files").TryGetProperty(required, out _))
                    throw new NoxException("Манифест ядер неполон. Повторите tools/fetch_native.py и пересоберите приложение.");
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateObject())
            {
                if (Path.GetFileName(file.Name) != file.Name) throw new NoxException("Некорректный манифест ядер.");
                var path = Path.Combine(NativeDirectory, file.Name);
                if (!File.Exists(path)) throw new NoxException("Отсутствуют VPN-ядра. Восстановите папку native из дистрибутива.");
                var binary = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                lease.Files.Add(binary); // Retain a deny-write/delete handle throughout the connection.
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, cancellation));
                if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(hash),
                    System.Text.Encoding.ASCII.GetBytes(file.Value.GetString()!)))
                    throw new NoxException("Проверка VPN-ядра не пройдена. Запуск остановлен.");
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private sealed class BinaryLease : IDisposable
    {
        public readonly List<FileStream> Files = [];
        public void Dispose() { foreach (var file in Files) file.Dispose(); Files.Clear(); }
    }
}
