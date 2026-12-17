/*
 * messages-video-still: one still picture from one video, for the Linux server (ConfinedVideoFrameExtractor.cs).
 *
 *   messages-video-still <longest side>   the video on standard input, to its end; the JPEG on standard output
 *
 * The video was sent by somebody else, so the process gives up everything but its two pipes and memory (confine.c), says
 * so with one line, and only then reads. The server sends the video only after that line.
 *
 * Exit status: 0 a picture was written, 1 none could be made, 2 the isolation was refused and nothing was read, 64 the
 * argument is wrong. A process the kernel ended (a forbidden call, a limit) made no picture either.
 *
 * FFmpeg (LGPL-2.1-or-later) is linked in, built with the demuxer, decoders and encoder named in the Dockerfile and
 * nothing else: no network protocol, no file protocol and no threads.
 */
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/display.h>
#include <libswscale/swscale.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include "confine.h"

static const char Ready[] = "messages-video-still confined\n";

enum { LargestSide = 4096 };
/* An 8K picture. A header may claim any size, and the memory limit alone would let a wide one through. */
static const int64_t LargestFrame = 8192LL * 4352;
/* Past a fade-in or a black first frame, never beyond a short clip's tenth: as the Windows server picks. */
static const int64_t IntoTheClip = AV_TIME_BASE / 2;
/* Frames looked at on the way there; the last one stands in when a clip's times never reach it. */
enum { FramesTried = 120 };

struct video { uint8_t *bytes; int64_t size, at; };

static int write_all(const uint8_t *bytes, size_t size)
{
    while (size > 0) {
        ssize_t wrote = write(STDOUT_FILENO, bytes, size);
        if (wrote <= 0) return -1;
        bytes += wrote;
        size -= (size_t)wrote;
    }
    return 0;
}

/* The whole video, in memory: an MP4's index is often at its end. Its size is bounded by the memory limit. */
static int read_video(struct video *video)
{
    int64_t room = 0;
    for (;;) {
        if (video->size == room) {
            room += 4 << 20;
            uint8_t *more = realloc(video->bytes, (size_t)room);
            if (!more) return -1;
            video->bytes = more;
        }
        ssize_t got = read(STDIN_FILENO, video->bytes + video->size, (size_t)(room - video->size));
        if (got < 0) return -1;
        if (got == 0) return video->size > 0 ? 0 : -1;
        video->size += got;
    }
}

static int video_read(void *opaque, uint8_t *into, int wanted)
{
    struct video *video = opaque;
    int64_t left = video->size - video->at;
    if (left <= 0) return AVERROR_EOF;
    if (wanted > left) wanted = (int)left;
    memcpy(into, video->bytes + video->at, (size_t)wanted);
    video->at += wanted;
    return wanted;
}

static int64_t video_seek(void *opaque, int64_t offset, int whence)
{
    struct video *video = opaque;
    if (whence & AVSEEK_SIZE) return video->size;
    whence &= ~AVSEEK_FORCE;
    if (whence == SEEK_CUR) offset += video->at;
    else if (whence == SEEK_END) offset += video->size;
    else if (whence != SEEK_SET) return AVERROR(EINVAL);
    if (offset < 0 || offset > video->size) return AVERROR(EINVAL);
    return video->at = offset;
}

/* A file may name another file or address that holds its media. There is none to open. */
static int open_nothing(AVFormatContext *format, AVIOContext **io, const char *url, int flags, AVDictionary **options)
{
    (void)format; (void)io; (void)url; (void)flags; (void)options;
    return AVERROR(EACCES);
}

static AVFormatContext *open_format(struct video *video)
{
    enum { Buffer = 64 * 1024 };
    AVFormatContext *format = avformat_alloc_context();
    uint8_t *buffer = av_malloc(Buffer);
    if (!format || !buffer) return NULL;
    format->pb = avio_alloc_context(buffer, Buffer, 0, video, video_read, NULL, video_seek);
    if (!format->pb) return NULL;
    format->io_open = open_nothing;
    format->flags |= AVFMT_FLAG_CUSTOM_IO;
    return avformat_open_input(&format, NULL, av_find_input_format("mov"), NULL) == 0 ? format : NULL;
}

static AVCodecContext *open_decoder(const AVStream *stream, const AVCodec *codec)
{
    AVCodecContext *decoder = avcodec_alloc_context3(codec);
    if (!decoder || avcodec_parameters_to_context(decoder, stream->codecpar) < 0) return NULL;
    decoder->pkt_timebase = stream->time_base;
    decoder->max_pixels = LargestFrame;
    /* Frames no other frame is drawn from are passed over unread: half the work on the way to the one wanted. */
    decoder->skip_frame = AVDISCARD_NONREF;
    return avcodec_open2(decoder, codec, NULL) == 0 ? decoder : NULL;
}

/* The frame the still is made from: the first at or after the wanted time, else the last one before it. */
static AVFrame *pick_frame(AVFormatContext *format, const AVStream *stream, AVCodecContext *decoder)
{
    AVPacket *packet = av_packet_alloc();
    AVFrame *frame = av_frame_alloc(), *kept = NULL;
    if (!packet || !frame) return NULL;

    /* The track's own length: the file's is worked out only by a longer look at it (avformat_find_stream_info), which
     * nothing here needs. */
    int64_t wanted = stream->duration > 0 ? FFMIN(av_rescale_q(IntoTheClip, AV_TIME_BASE_Q, stream->time_base), stream->duration / 10) : 0;
    if (stream->start_time != AV_NOPTS_VALUE) wanted += stream->start_time;

    int ended = 0;
    for (int tried = 0; tried < FramesTried;) {
        int got = avcodec_receive_frame(decoder, frame);
        if (got == 0) {
            tried++;
            av_frame_free(&kept);
            kept = frame;
            if (kept->best_effort_timestamp == AV_NOPTS_VALUE || kept->best_effort_timestamp >= wanted) break;
            if (!(frame = av_frame_alloc())) break;
        } else if (got == AVERROR(EAGAIN) && !ended) {
            int read;
            while ((read = av_read_frame(format, packet)) == 0 && packet->stream_index != stream->index) av_packet_unref(packet);
            ended = read < 0;
            /* A packet the decoder refuses is passed over; the next may be whole. */
            avcodec_send_packet(decoder, ended ? NULL : packet);
            av_packet_unref(packet);
        } else break;
    }
    return kept;
}

static int even(double side) { int whole = (int)(side / 2 + 0.5) * 2; return whole < 2 ? 2 : whole; }

static AVFrame *new_picture(int width, int height)
{
    AVFrame *picture = av_frame_alloc();
    if (!picture) return NULL;
    picture->format = AV_PIX_FMT_YUV420P;
    picture->width = width;
    picture->height = height;
    /* What a JPEG means by its numbers. */
    picture->color_range = AVCOL_RANGE_JPEG;
    picture->colorspace = AVCOL_SPC_SMPTE170M;
    picture->color_primaries = AVCOL_PRI_BT709;
    picture->color_trc = AVCOL_TRC_IEC61966_2_1;
    return av_frame_get_buffer(picture, 0) == 0 ? picture : NULL;
}

/* Scaled so that its longer side is at most longest, never up, with square pixels. An HDR clip's brightness and wider
 * colors are read as ordinary ones, so its still is a little flat: FFmpeg's own conversion starts threads, which the
 * isolation forbids. */
static AVFrame *scale(AVFrame *frame, AVRational pixel, int longest)
{
    double width = frame->width, height = frame->height;
    if (pixel.num > 0 && pixel.den > 0) width = width * pixel.num / pixel.den;
    double most = FFMAX(width, height), by = most > longest ? longest / most : 1;
    AVFrame *scaled = new_picture(even(FFMIN(width * by, longest)), even(FFMIN(height * by, longest)));
    SwsContext *scaler = sws_alloc_context();
    if (!scaled || !scaler) return NULL;
    scaler->threads = 1;
    scaler->flags = SWS_AREA;
    frame->color_primaries = scaled->color_primaries;
    frame->color_trc = scaled->color_trc;
    /* An interlaced frame is drawn whole, as it is: the scaler refuses to make an ordinary picture of one. */
    frame->flags &= ~AV_FRAME_FLAG_INTERLACED;
    return sws_scale_frame(scaler, scaled, frame) >= 0 ? scaled : NULL;
}

/* The turn (and mirroring) a phone records beside the video instead of turning its pixels, done to the pixels. Returns
 * the picture itself when there is none, or one that is no whole quarter turn. */
static AVFrame *upright(AVFrame *picture, const AVStream *stream)
{
    const AVPacketSideData *side = av_packet_side_data_get(stream->codecpar->coded_side_data, stream->codecpar->nb_coded_side_data,
        AV_PKT_DATA_DISPLAYMATRIX);
    if (!side || side->size < 9 * sizeof(int32_t)) return picture;
    int32_t m[9];
    memcpy(m, side->data, sizeof m);
    /* (x, y) is shown at (a x + c y, b x + d y): either a and d alone are set, or b and c alone. */
    int a = (m[0] > 0) - (m[0] < 0), b = (m[1] > 0) - (m[1] < 0), c = (m[3] > 0) - (m[3] < 0), d = (m[4] > 0) - (m[4] < 0);
    int turned = !a && !d && b && c;
    if (!turned && !(a && d && !b && !c)) return picture;
    if (!turned && a > 0 && d > 0) return picture;

    AVFrame *shown = new_picture(turned ? picture->height : picture->width, turned ? picture->width : picture->height);
    if (!shown) return NULL;
    for (int plane = 0; plane < 3; plane++) {
        int half = plane > 0, width = picture->width >> half, height = picture->height >> half;
        for (int y = 0; y < height; y++) {
            const uint8_t *from = picture->data[plane] + (ptrdiff_t)y * picture->linesize[plane];
            for (int x = 0; x < width; x++) {
                int toX = turned ? (c > 0 ? y : height - 1 - y) : (a > 0 ? x : width - 1 - x);
                int toY = turned ? (b > 0 ? x : width - 1 - x) : (d > 0 ? y : height - 1 - y);
                shown->data[plane][(ptrdiff_t)toY * shown->linesize[plane] + toX] = from[x];
            }
        }
    }
    return shown;
}

static AVPacket *encode(AVFrame *picture)
{
    const AVCodec *codec = avcodec_find_encoder(AV_CODEC_ID_MJPEG);
    AVCodecContext *encoder = codec ? avcodec_alloc_context3(codec) : NULL;
    AVPacket *jpeg = av_packet_alloc();
    if (!encoder || !jpeg) return NULL;
    encoder->width = picture->width;
    encoder->height = picture->height;
    encoder->pix_fmt = picture->format;
    encoder->color_range = picture->color_range;
    encoder->colorspace = picture->colorspace;
    encoder->time_base = (AVRational){ 1, 1 };
    encoder->flags |= AV_CODEC_FLAG_QSCALE;
    encoder->global_quality = picture->quality = 4 * FF_QP2LAMBDA;
    picture->pts = 0;
    if (avcodec_open2(encoder, codec, NULL) < 0 || avcodec_send_frame(encoder, picture) < 0) return NULL;
    return avcodec_receive_packet(encoder, jpeg) == 0 ? jpeg : NULL;
}

/* Nothing is freed on the way: the process ends with the picture. */
static int make_still(struct video *video, int longest)
{
    AVFormatContext *format = open_format(video);
    if (!format) return 1;
    const AVCodec *codec = NULL;
    int index = av_find_best_stream(format, AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
    if (index < 0 || !codec) return 1;
    AVStream *stream = format->streams[index];
    AVCodecContext *decoder = open_decoder(stream, codec);
    if (!decoder) return 1;
    AVFrame *frame = pick_frame(format, stream, decoder);
    if (!frame) return 1;
    AVFrame *picture = scale(frame, av_guess_sample_aspect_ratio(format, stream, frame), longest);
    if (!picture || !(picture = upright(picture, stream))) return 1;
    AVPacket *jpeg = encode(picture);
    return jpeg && write_all(jpeg->data, (size_t)jpeg->size) == 0 ? 0 : 1;
}

int main(int count, char **arguments)
{
    char *end = NULL;
    long longest = count == 2 ? strtol(arguments[1], &end, 10) : 0;
    if (count != 2 || *end || longest < 2 || longest > LargestSide) return 64;

    if (confine() != 0) return 2;
    av_log_set_level(AV_LOG_QUIET);
    struct video video = { 0 };
    if (write_all((const uint8_t *)Ready, sizeof Ready - 1) != 0 || read_video(&video) != 0) _exit(1);
    _exit(make_still(&video, (int)longest));
}
