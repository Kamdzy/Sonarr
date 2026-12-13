using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Common.Cloud;

namespace NzbDrone.Common.Test.CloudTests
{
    [TestFixture]
    public class SonarrCloudRequestBuilderFixture
    {
        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        public void should_use_upstream_skyhook_when_no_url_is_configured(string configured)
        {
            SonarrCloudRequestBuilder.SkyHookUrl(configured).Should().Be("https://skyhook.sonarr.tv/v2/tvdb/{route}/");
        }

        [Test]
        public void should_use_the_configured_skyhook_url()
        {
            SonarrCloudRequestBuilder.SkyHookUrl(" http://192.168.178.102:2047/v2/anidb/{route}/ ")
                .Should().Be("http://192.168.178.102:2047/v2/anidb/{route}/");
        }
    }
}
