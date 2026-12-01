#define _GNU_SOURCE
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#include <libavcodec/avcodec.h>
#include <libavutil/avutil.h>
#include <libavutil/hwcontext.h>
#include <libavutil/imgutils.h>
#include <libswscale/swscale.h>

#include <X11/Xlib.h>
#include <X11/Xatom.h>
#include <X11/extensions/XInput2.h>

typedef struct {
    AVCodecContext* codec_ctx;
    AVBufferRef* hw_device_ctx;
    AVFrame* frame;
    AVFrame* sw_frame;
    AVPacket* pkt;
    struct SwsContext* sws_ctx;
    int sws_width;
    int sws_height;
    int sws_fmt;
    enum AVPixelFormat hw_pix_fmt;
    int using_vaapi;
} ScamDecoder;

static enum AVPixelFormat get_hw_format(AVCodecContext* ctx, const enum AVPixelFormat* pix_fmts) {
    ScamDecoder* dec = (ScamDecoder*)ctx->opaque;
    const enum AVPixelFormat* p;
    for (p = pix_fmts; *p != AV_PIX_FMT_NONE; p++) {
        if (dec && dec->using_vaapi && *p == dec->hw_pix_fmt) {
            return *p;
        }
    }
    // Fallback to first non-HW software pixel format (e.g., YUV420P)
    for (p = pix_fmts; *p != AV_PIX_FMT_NONE; p++) {
        if (*p != AV_PIX_FMT_VAAPI) {
            if (dec) dec->using_vaapi = 0;
            return *p;
        }
    }
    return pix_fmts[0];
}

void* scam_decoder_create(int prefer_vaapi, char* backend_out, int backend_out_len) {
    const AVCodec* codec = avcodec_find_decoder(AV_CODEC_ID_H264);
    if (!codec) {
        if (backend_out && backend_out_len > 0) snprintf(backend_out, backend_out_len, "Missing H264");
        return NULL;
    }

    ScamDecoder* dec = (ScamDecoder*)calloc(1, sizeof(ScamDecoder));
    if (!dec) return NULL;

    dec->codec_ctx = avcodec_alloc_context3(codec);
    dec->frame = av_frame_alloc();
    dec->sw_frame = av_frame_alloc();
    dec->pkt = av_packet_alloc();
    if (!dec->codec_ctx || !dec->frame || !dec->sw_frame || !dec->pkt) {
        if (dec->pkt) av_packet_free(&dec->pkt);
        if (dec->sw_frame) av_frame_free(&dec->sw_frame);
        if (dec->frame) av_frame_free(&dec->frame);
        if (dec->codec_ctx) avcodec_free_context(&dec->codec_ctx);
        free(dec);
        return NULL;
    }

    dec->codec_ctx->opaque = dec;
    dec->codec_ctx->flags |= AV_CODEC_FLAG_LOW_DELAY;
    dec->codec_ctx->flags2 |= AV_CODEC_FLAG2_FAST;
    dec->codec_ctx->thread_count = 2;
    dec->codec_ctx->thread_type = FF_THREAD_SLICE;
    dec->hw_pix_fmt = AV_PIX_FMT_VAAPI;

    if (prefer_vaapi) {
        if (av_hwdevice_ctx_create(&dec->hw_device_ctx, AV_HWDEVICE_TYPE_VAAPI, NULL, NULL, 0) >= 0) {
            dec->codec_ctx->hw_device_ctx = av_buffer_ref(dec->hw_device_ctx);
            dec->codec_ctx->get_format = get_hw_format;
            dec->using_vaapi = 1;
        }
    }

    if (avcodec_open2(dec->codec_ctx, codec, NULL) < 0) {
        // Retry pure software if VA-API open failed
        if (dec->using_vaapi) {
            dec->using_vaapi = 0;
            av_buffer_unref(&dec->codec_ctx->hw_device_ctx);
            av_buffer_unref(&dec->hw_device_ctx);
            dec->codec_ctx->get_format = NULL;
            if (avcodec_open2(dec->codec_ctx, codec, NULL) < 0) {
                av_packet_free(&dec->pkt);
                av_frame_free(&dec->sw_frame);
                av_frame_free(&dec->frame);
                avcodec_free_context(&dec->codec_ctx);
                free(dec);
                return NULL;
            }
        } else {
            av_packet_free(&dec->pkt);
            av_frame_free(&dec->sw_frame);
            av_frame_free(&dec->frame);
            avcodec_free_context(&dec->codec_ctx);
            free(dec);
            return NULL;
        }
    }

    if (backend_out && backend_out_len > 0) {
        snprintf(backend_out, backend_out_len, dec->using_vaapi ? "FFmpeg VA-API (HW)" : "FFmpeg H.264 (CPU)");
    }

    return dec;
}

int scam_decoder_decode(
    void* handle,
    const uint8_t* nal_data,
    int nal_len,
    uint8_t* out_bgra,
    int out_stride,
    int max_w,
    int max_h,
    int* out_w,
    int* out_h,
    int* out_is_vaapi) {

    ScamDecoder* dec = (ScamDecoder*)handle;
    if (!dec || !nal_data || nal_len <= 0 || !out_bgra) return -1;

    dec->pkt->data = (uint8_t*)nal_data;
    dec->pkt->size = nal_len;

    int ret = avcodec_send_packet(dec->codec_ctx, dec->pkt);
    if (ret < 0) return -2;

    int decoded_any = 0;
    while (ret >= 0) {
        ret = avcodec_receive_frame(dec->codec_ctx, dec->frame);
        if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) {
            break;
        }
        if (ret < 0) {
            return -3;
        }

        AVFrame* src = dec->frame;
        if (dec->frame->format == AV_PIX_FMT_VAAPI) {
            av_frame_unref(dec->sw_frame);
            if (av_hwframe_transfer_data(dec->sw_frame, dec->frame, 0) < 0) {
                av_frame_unref(dec->frame);
                return -4;
            }
            src = dec->sw_frame;
        }

        int w = src->width;
        int h = src->height;
        if (w <= 0 || h <= 0 || w > max_w || h > max_h) {
            if (out_w) *out_w = w;
            if (out_h) *out_h = h;
            av_frame_unref(dec->frame);
            return 1; // Caller must reallocate larger framebuffer
        }

        if (!dec->sws_ctx || dec->sws_width != w || dec->sws_height != h || dec->sws_fmt != src->format) {
            if (dec->sws_ctx) sws_freeContext(dec->sws_ctx);
            dec->sws_ctx = sws_getContext(
                w, h, (enum AVPixelFormat)src->format,
                w, h, AV_PIX_FMT_BGRA,
                SWS_FAST_BILINEAR, NULL, NULL, NULL);
            dec->sws_width = w;
            dec->sws_height = h;
            dec->sws_fmt = src->format;
        }

        if (dec->sws_ctx) {
            uint8_t* dst_slices[4] = { out_bgra, NULL, NULL, NULL };
            int dst_linesizes[4] = { out_stride, 0, 0, 0 };
            sws_scale(dec->sws_ctx, (const uint8_t* const*)src->data, src->linesize, 0, h, dst_slices, dst_linesizes);
            if (out_w) *out_w = w;
            if (out_h) *out_h = h;
            if (out_is_vaapi) *out_is_vaapi = dec->using_vaapi;
            decoded_any = 2;
        }

        av_frame_unref(dec->frame);
    }

    return decoded_any;
}

void scam_decoder_destroy(void* handle) {
    ScamDecoder* dec = (ScamDecoder*)handle;
    if (!dec) return;
    if (dec->sws_ctx) sws_freeContext(dec->sws_ctx);
    if (dec->pkt) av_packet_free(&dec->pkt);
    if (dec->sw_frame) av_frame_free(&dec->sw_frame);
    if (dec->frame) av_frame_free(&dec->frame);
    if (dec->codec_ctx) avcodec_free_context(&dec->codec_ctx);
    if (dec->hw_device_ctx) av_buffer_unref(&dec->hw_device_ctx);
    free(dec);
}

int scam_xi2_set_device_enabled(const char* device_name, int enabled) {
    if (!device_name) return -1;
    Display* dpy = XOpenDisplay(NULL);
    if (!dpy) return -2;

    int opcode, event, error;
    if (!XQueryExtension(dpy, "XInputExtension", &opcode, &event, &error)) {
        XCloseDisplay(dpy);
        return -3;
    }

    Atom prop_enabled = XInternAtom(dpy, "Device Enabled", True);
    if (prop_enabled == None) {
        XCloseDisplay(dpy);
        return -4;
    }

    int ndevices = 0;
    XIDeviceInfo* devices = XIQueryDevice(dpy, XIAllDevices, &ndevices);
    int result = -5;

    for (int i = 0; i < ndevices; i++) {
        if (devices[i].use == XISlavePointer && devices[i].name && strcmp(devices[i].name, device_name) == 0) {
            unsigned char val = enabled ? 1 : 0;
            XIChangeProperty(dpy, devices[i].deviceid, prop_enabled, XA_INTEGER, 8, XIPropModeReplace, &val, 1);
            XFlush(dpy);
            result = 0;
            break;
        }
    }

    if (devices) XIFreeDeviceInfo(devices);
    XCloseDisplay(dpy);
    return result;
}
