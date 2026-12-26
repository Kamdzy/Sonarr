using System.Data;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Converters;
using NzbDrone.Core.MediaFiles.MediaInfo;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Converters
{
    [TestFixture]
    public class MediaInfoConverterFixture : CoreTest<EmbeddedDocumentConverter<MediaInfoModel>>
    {
        [Test]
        public void should_not_store_the_raw_stream_data()
        {
            var parameter = new Mock<IDbDataParameter>();
            parameter.SetupProperty(p => p.Value);

            Subject.SetValue(parameter.Object, new MediaInfoModel { VideoFormat = "h264", RawStreamData = "raw ffprobe output" });

            var json = (string)parameter.Object.Value;

            json.Should().Contain("\"videoFormat\": \"h264\"");
            json.Should().NotContain("raw");
        }

        [Test]
        public void should_not_load_the_raw_stream_data_of_an_existing_row()
        {
            var mediaInfo = Subject.Parse("{ \"rawStreamData\": \"raw ffprobe output\", \"videoFormat\": \"h264\" }");

            mediaInfo.VideoFormat.Should().Be("h264");
            mediaInfo.RawStreamData.Should().BeNull();
        }
    }
}
