using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Linecast
{
    internal static class CoverImageLoader
    {
        public static async Task<BitmapSource> LoadAsync(string url, HttpClient http, CancellationToken cancel)
        {
            if (!CoverArt.IsAllowed(url)) return null;
            try
            {
                using (var response = await http.GetAsync(url, cancel))
                {
                    if (!response.IsSuccessStatusCode) return null;
                    var type = response.Content.Headers.ContentType;
                    if (type == null || !type.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
                    var bytes = await response.Content.ReadAsByteArrayAsync();
                    cancel.ThrowIfCancellationRequested();
                    if (bytes.Length == 0 || bytes.Length > 2 * 1024 * 1024) return null;
                    using (var stream = new MemoryStream(bytes, false))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = 320;
                        bitmap.StreamSource = stream;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        return bitmap;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
        }
    }
}
