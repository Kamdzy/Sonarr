using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using FFMpegCore;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Serializer;

namespace NzbDrone.Core.MediaFiles.MediaInfo
{
    public interface IVideoFileInfoReader
    {
        MediaInfoModel GetMediaInfo(string filename);
        TimeSpan? GetRunTime(string filename);
    }

    public class VideoFileInfoReader : IVideoFileInfoReader
    {
        private readonly IDiskProvider _diskProvider;
        private readonly Logger _logger;

        public const int MINIMUM_MEDIA_INFO_SCHEMA_REVISION = 14;
        public const int CURRENT_MEDIA_INFO_SCHEMA_REVISION = 14;

        private static readonly string[] ValidHdrColourPrimaries = { "bt2020" };
        private static readonly string[] HlgTransferFunctions = { "arib-std-b67" };
        private static readonly string[] PqTransferFunctions = { "smpte2084" };
        private static readonly string[] ValidHdrTransferFunctions = HlgTransferFunctions.Concat(PqTransferFunctions).ToArray();
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(5);

        // Fork: media info of a file whose path, size and last write time are unchanged is read from this cache instead
        // of running ffprobe again (upstream's TODO below). Completed downloads that cannot be imported (not an upgrade,
        // episode not in the release, unparsable) are evaluated again on every ProcessMonitoredDownloads (every minute),
        // and each evaluation probed every file again: 217 such downloads kept ffprobe at ~1 run per second, reading up
        // to 50 MB each (2026-12-13).
        // Size: those downloads held 153 video files (54 on a second instance), and an entry is ffprobe's JSON plus the
        // model, ~20 KB (up to ~50 KB). They are evaluated in the same order every minute, so a cache smaller than that
        // set would miss on every lookup (least-recently-used evicts each file just before it is needed again): 2000
        // entries keep room for a far larger backlog in ~40 MB (under 100 MB at the largest entries seen).
        private readonly MediaInfoCache _cache = new MediaInfoCache(2000);

        // the ffprobe call (filename, custom arguments, cancellation); replaced in tests to count probes
        internal Func<string, string, CancellationToken, IMediaAnalysis> Analyse { get; set; } = (filename, arguments, cancellationToken) =>
            FFProbe.AnalyseAsync(filename, customArguments: arguments, cancellationToken: cancellationToken).GetAwaiter().GetResult();

        public VideoFileInfoReader(IDiskProvider diskProvider, Logger logger)
        {
            _diskProvider = diskProvider;
            _logger = logger;

            // We bundle ffprobe for all platforms
            GlobalFFOptions.Configure(options => options.BinaryFolder = AppDomain.CurrentDomain.BaseDirectory);
        }

        public MediaInfoModel GetMediaInfo(string filename)
        {
            if (!_diskProvider.FileExists(filename))
            {
                throw new FileNotFoundException("Media file does not exist: " + filename);
            }

            if (MediaFileExtensions.DiskExtensions
                .Concat(MediaFileExtensions.StreamingExtensions)
                .Contains(Path.GetExtension(filename)))
            {
                return null;
            }

            var key = $"{filename}|{_diskProvider.GetFileSize(filename)}|{_diskProvider.FileGetLastWrite(filename).Ticks}";

            if (_cache.TryGet(key, out var cached))
            {
                _logger.Trace("Media info for {0} from the cache", filename);

                return cached;
            }

            var mediaInfo = ReadMediaInfo(filename);

            if (mediaInfo != null)
            {
                _cache.Add(key, mediaInfo);
            }

            return mediaInfo;
        }

        private MediaInfoModel ReadMediaInfo(string filename)
        {
            try
            {
                _logger.Debug("Getting media info from {0}", filename);

                using var cts = new CancellationTokenSource(ProbeTimeout);

                var analysis = Analyse(filename, "-probesize 50000000", cts.Token);
                var primaryVideoStream = GetPrimaryVideoStream(analysis);

                if (analysis.PrimaryAudioStream?.ChannelLayout.IsNullOrWhiteSpace() ?? true)
                {
                    analysis = Analyse(filename, "-probesize 150000000 -analyzeduration 150000000", cts.Token);
                }

                var mediaInfoModel = new MediaInfoModel();
                mediaInfoModel.ContainerFormat = analysis.Format.FormatName;
                mediaInfoModel.VideoFormat = primaryVideoStream?.CodecName;
                mediaInfoModel.VideoCodecID = primaryVideoStream?.CodecTagString;
                mediaInfoModel.VideoProfile = primaryVideoStream?.Profile;
                mediaInfoModel.VideoBitrate = GetBitrate(primaryVideoStream);
                mediaInfoModel.VideoBitDepth = GetPixelFormat(primaryVideoStream?.PixelFormat)?.Components.Min(x => x.BitDepth) ?? 8;
                mediaInfoModel.VideoColourPrimaries = primaryVideoStream?.ColorPrimaries;
                mediaInfoModel.VideoTransferCharacteristics = primaryVideoStream?.ColorTransfer;
                mediaInfoModel.Height = primaryVideoStream?.Height ?? 0;
                mediaInfoModel.Width = primaryVideoStream?.Width ?? 0;
                mediaInfoModel.RunTime = GetBestRuntime(analysis.PrimaryAudioStream?.Duration, primaryVideoStream?.Duration, analysis.Format.Duration);
                mediaInfoModel.VideoFps = primaryVideoStream?.RealFrameRate ?? 0;
                mediaInfoModel.ScanType = primaryVideoStream?.FieldOrder switch
                {
                    "tt" or "bb" or "tb" or "bt" => "Interlaced",
                    _ => "Progressive"
                };
                mediaInfoModel.RawStreamData = analysis.Json;

                mediaInfoModel.AudioStreams = analysis.AudioStreams?
                    .OrderBy(stream => stream.Index)
                    .Select(stream =>
                    {
                        var model = new MediaInfoAudioStreamModel
                        {
                            Language = stream.Language.IsNotNullOrWhiteSpace() ? stream.Language : "und",
                            Format = stream.CodecName,
                            CodecId = stream.CodecTagString,
                            Profile = stream.Profile,
                            Bitrate = GetBitrate(stream),
                            Channels = stream.Channels ?? 0,
                            ChannelPositions = stream.ChannelLayout
                        };

                        if ((stream.Tags?.TryGetValue("title", out var audioTitle) ?? false) && audioTitle.IsNotNullOrWhiteSpace())
                        {
                            model.Title = audioTitle.Trim();
                        }
                        else if ((stream.Tags?.TryGetValue("name", out var audioName) ?? false) && audioName.IsNotNullOrWhiteSpace())
                        {
                            model.Title = audioName.Trim();
                        }

                        return  model;
                    })
                    .ToList();

                mediaInfoModel.SubtitleStreams = analysis.SubtitleStreams?
                    .Where(stream => stream.Language.IsNotNullOrWhiteSpace())
                    .OrderBy(stream => stream.Index)
                    .Select(stream =>
                    {
                        var model = new MediaInfoSubtitleStreamModel
                        {
                            Language = stream.Language,
                            Format = stream.CodecName,
                        };

                        if ((stream.Tags?.TryGetValue("title", out var subtitleTitle) ?? false) && subtitleTitle.IsNotNullOrWhiteSpace())
                        {
                            model.Title = subtitleTitle.Trim();
                        }
                        else if ((stream.Tags?.TryGetValue("name", out var subtitleName) ?? false) && subtitleName.IsNotNullOrWhiteSpace())
                        {
                            model.Title = subtitleName.Trim();
                        }

                        if (stream.Disposition?.TryGetValue("forced", out var forcedSubtitle) ?? false)
                        {
                            model.Forced = forcedSubtitle;
                        }

                        if (stream.Disposition?.TryGetValue("hearing_impaired", out var hearingImpairedSubtitle) ?? false)
                        {
                            model.HearingImpaired = hearingImpairedSubtitle;
                        }

                        return  model;
                    })
                    .ToList();

                mediaInfoModel.SchemaRevision = CURRENT_MEDIA_INFO_SCHEMA_REVISION;

                if (analysis.Format.Tags?.TryGetValue("title", out var title) ?? false)
                {
                    mediaInfoModel.Title = title;
                }

                FFProbeFrames frames = null;

                // if it looks like PQ10 or similar HDR, do a frame analysis to figure out which type it is
                if (PqTransferFunctions.Contains(mediaInfoModel.VideoTransferCharacteristics))
                {
                    var videoStreamIndex = analysis.VideoStreams.ToList().FindIndex(stream => stream.Index == primaryVideoStream?.Index);
                    frames = FFProbe.GetFramesAsync(filename, customArguments: $"-read_intervals \"%+#1\" -select_streams v:{(videoStreamIndex == -1 ? 0 : videoStreamIndex)}", cancellationToken: cts.Token).GetAwaiter().GetResult();
                }

                var streamSideData = primaryVideoStream?.SideData ?? new List<IReadOnlyDictionary<string, JsonNode>>().AsReadOnly();
                var framesSideData = frames?.Frames.ToList().FirstOrDefault()?.SideData ?? new List<IReadOnlyDictionary<string, JsonNode>>().AsReadOnly();

                var sideData = streamSideData.Concat(framesSideData).ToList();
                mediaInfoModel.VideoHdrFormat = GetHdrFormat(mediaInfoModel.VideoBitDepth, mediaInfoModel.VideoColourPrimaries, mediaInfoModel.VideoTransferCharacteristics, sideData);

                return mediaInfoModel;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Unable to parse media info from file: {0}", filename);
            }

            return null;
        }

        public TimeSpan? GetRunTime(string filename)
        {
            var info = GetMediaInfo(filename);

            return info?.RunTime;
        }

        private static TimeSpan GetBestRuntime(TimeSpan? audio, TimeSpan? video, TimeSpan general)
        {
            if (!video.HasValue || video.Value.TotalMilliseconds == 0)
            {
                if (!audio.HasValue || audio.Value.TotalMilliseconds == 0)
                {
                    return general;
                }

                return audio.Value;
            }

            return video.Value;
        }

        private static long GetBitrate(MediaStream mediaStream)
        {
            if (mediaStream?.BitRate is > 0)
            {
                return mediaStream.BitRate.Value;
            }

            if ((mediaStream?.Tags?.TryGetValue("BPS", out var bitratePerSecond) ?? false) && bitratePerSecond.IsNotNullOrWhiteSpace())
            {
                return Convert.ToInt64(bitratePerSecond);
            }

            return 0;
        }

        private static VideoStream GetPrimaryVideoStream(IMediaAnalysis mediaAnalysis)
        {
            if (mediaAnalysis.VideoStreams.Count <= 1)
            {
                return mediaAnalysis.PrimaryVideoStream;
            }

            // motion image codec streams are often in front of the main video stream
            var codecFilter = new[] { "mjpeg", "png" };

            return mediaAnalysis.VideoStreams.FirstOrDefault(s => !codecFilter.Contains(s.CodecName)) ?? mediaAnalysis.PrimaryVideoStream;
        }

        private static FFProbePixelFormat GetPixelFormat(string format)
        {
            if (format.IsNullOrWhiteSpace())
            {
                return null;
            }

            return FFProbe.TryGetPixelFormat(format, out var pixelFormat) ? pixelFormat : null;
        }

        public static HdrFormat GetHdrFormat(int bitDepth, string colorPrimaries, string transferFunction, IReadOnlyList<IReadOnlyDictionary<string, JsonNode>> sideData)
        {
            if (bitDepth < 10)
            {
                return HdrFormat.None;
            }

            if (TryGetSideData(sideData, FFMpegCoreSideDataTypes.DoviConfigurationRecordSideData, out var dovi))
            {
                var hasHdr10Plus = TryGetSideData(sideData, FFMpegCoreSideDataTypes.HdrDynamicMetadataSpmte2094, out _);

                dovi.TryGetValue("dv_bl_signal_compatibility_id", out var dvBlSignalCompatibilityId);

                return dvBlSignalCompatibilityId?.GetValue<int>() switch
                {
                    1 => hasHdr10Plus ? HdrFormat.DolbyVisionHdr10Plus : HdrFormat.DolbyVisionHdr10,
                    2 => HdrFormat.DolbyVisionSdr,
                    4 => HdrFormat.DolbyVisionHlg,
                    6 => hasHdr10Plus ? HdrFormat.DolbyVisionHdr10Plus : HdrFormat.DolbyVisionHdr10,
                    _ => HdrFormat.DolbyVision
                };
            }

            if (!ValidHdrColourPrimaries.Contains(colorPrimaries) || !ValidHdrTransferFunctions.Contains(transferFunction))
            {
                return HdrFormat.None;
            }

            if (HlgTransferFunctions.Contains(transferFunction))
            {
                return HdrFormat.Hlg10;
            }

            if (PqTransferFunctions.Contains(transferFunction))
            {
                if (TryGetSideData(sideData, FFMpegCoreSideDataTypes.HdrDynamicMetadataSpmte2094, out _))
                {
                    return HdrFormat.Hdr10Plus;
                }

                if (TryGetSideData(sideData, FFMpegCoreSideDataTypes.MasteringDisplayMetadata, out _) ||
                    TryGetSideData(sideData, FFMpegCoreSideDataTypes.ContentLightLevelMetadata, out _))
                {
                    return HdrFormat.Hdr10;
                }

                return HdrFormat.Pq10;
            }

            return HdrFormat.None;
        }

        private static bool TryGetSideData(IReadOnlyList<IReadOnlyDictionary<string, JsonNode>> list, string name, out IReadOnlyDictionary<string, JsonNode> result)
        {
            result = list?.FirstOrDefault(item =>
                item.TryGetValue("side_data_type", out var rawSideDataType) &&
                rawSideDataType.GetValue<string>().Equals(name, StringComparison.OrdinalIgnoreCase));

            return result != null;
        }
    }

    // A bounded least-recently-used cache of media info. Entries are stored as JSON and every hit returns a new model,
    // so a caller that changes the model it got cannot change what later callers get. Title is [JsonIgnore]d (it is not
    // stored in the database) and is kept next to the JSON.
    internal sealed class MediaInfoCache
    {
        private readonly int _capacity;
        private readonly object _lock = new object();
        private readonly Dictionary<string, LinkedListNode<(string Key, string Json, string Title)>> _entries = new Dictionary<string, LinkedListNode<(string Key, string Json, string Title)>>();
        private readonly LinkedList<(string Key, string Json, string Title)> _order = new LinkedList<(string Key, string Json, string Title)>();

        public MediaInfoCache(int capacity)
        {
            _capacity = capacity;
        }

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _entries.Count;
                }
            }
        }

        public bool TryGet(string key, out MediaInfoModel mediaInfo)
        {
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out var node))
                {
                    mediaInfo = null;

                    return false;
                }

                _order.Remove(node);
                _order.AddFirst(node);
                mediaInfo = STJson.Deserialize<MediaInfoModel>(node.Value.Json);
                mediaInfo.Title = node.Value.Title;

                return true;
            }
        }

        public void Add(string key, MediaInfoModel mediaInfo)
        {
            var entry = (key, STJson.ToJson(mediaInfo), mediaInfo.Title);

            lock (_lock)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                }

                _entries[key] = _order.AddFirst(entry);

                while (_entries.Count > _capacity)
                {
                    var oldest = _order.Last;
                    _order.RemoveLast();
                    _entries.Remove(oldest.Value.Key);
                }
            }
        }
    }
}
