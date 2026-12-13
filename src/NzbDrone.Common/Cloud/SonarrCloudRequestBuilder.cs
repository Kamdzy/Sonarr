using System;
using NzbDrone.Common.Http;

namespace NzbDrone.Common.Cloud
{
    public interface ISonarrCloudRequestBuilder
    {
        IHttpRequestBuilderFactory Services { get; }
        IHttpRequestBuilderFactory SkyHookTvdb { get; }
    }

    public class SonarrCloudRequestBuilder : ISonarrCloudRequestBuilder
    {
        // Fork: the metadata source is upstream's SkyHook unless SONARR_SKYHOOK_URL names another one, so one image
        // serves every instance: the one that uses the AniDB proxy on the home server sets it
        // (http://192.168.178.102:2047/v2/anidb/{route}/), the others leave it unset.
        public const string SkyHookUrlVariable = "SONARR_SKYHOOK_URL";
        public const string UpstreamSkyHookUrl = "https://skyhook.sonarr.tv/v2/tvdb/{route}/";

        public SonarrCloudRequestBuilder()
        {
            Services = new HttpRequestBuilder("https://services.sonarr.tv/v1/")
                .CreateFactory();

            SkyHookTvdb = new HttpRequestBuilder(SkyHookUrl(Environment.GetEnvironmentVariable(SkyHookUrlVariable)))
                .CreateFactory();
        }

        public static string SkyHookUrl(string configured)
        {
            return string.IsNullOrWhiteSpace(configured) ? UpstreamSkyHookUrl : configured.Trim();
        }

        public IHttpRequestBuilderFactory Services { get; }

        public IHttpRequestBuilderFactory SkyHookTvdb { get; }
    }
}
