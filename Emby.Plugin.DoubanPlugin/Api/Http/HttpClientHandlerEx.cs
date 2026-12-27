using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DoubanPlugin.Api.Http
{
    public class HttpClientHandlerEx : HttpClientHandler
    {
        public HttpClientHandlerEx()
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            CookieContainer = new CookieContainer();
            UseCookies = true;
        }

        protected override Task<HttpResponseMessage> SendAsync(
       HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return base.SendAsync(request, cancellationToken);
        }
    }
}
