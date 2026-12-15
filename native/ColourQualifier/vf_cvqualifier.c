/* SPDX-License-Identifier: LGPL-2.1-or-later
 * Optional FFmpeg source filter; apply before configure in a separate build.
 */
#include <errno.h>
#include <stddef.h>
#include <stdlib.h>
#include "config.h"
#include "libavutil/common.h"
#include "libavutil/avassert.h"
#include "libavutil/intreadwrite.h"
#include "libavutil/opt.h"
#include "avfilter.h"
#include "filters.h"
#include "video.h"
#include "cvqualifier_kernel.h"

typedef struct CVContext {
    const AVClass *class;
    char *slots;
    CVQualifier q[4];
    int count;
} CVContext;

#define OFFSET(x) offsetof(CVContext,x)
#define FLAGS (AV_OPT_FLAG_VIDEO_PARAM | AV_OPT_FLAG_FILTERING_PARAM)
static const AVOption cvqualifier_options[] = {
    { "slots", "one to four slash-separated qualifier vectors, separated by |",
      OFFSET(slots), AV_OPT_TYPE_STRING, {.str=NULL}, 0, 0, FLAGS },
    { NULL }
};
AVFILTER_DEFINE_CLASS(cvqualifier);

static av_cold int init(AVFilterContext *ctx)
{
    CVContext *s=ctx->priv;
    const char *p=s->slots;
    static const double lo[11]={0,1,0,0,0,0,0,0,-180,0,-.5};
    static const double hi[11]={360,180,180,1,1,1,1,.5,180,2,.5};
    if(!p || !*p)return AVERROR(EINVAL);
    while(*p) {
        double v[11];
        if(s->count==4)return AVERROR(EINVAL);
        for(int i=0;i<11;i++) {
            char *end;
            errno=0;
            v[i]=strtod(p,&end);
            if(end==p || errno==ERANGE || !isfinite(v[i]) || v[i]<lo[i] || v[i]>hi[i])
                return AVERROR(EINVAL);
            p=end;
            if(i<10) { if(*p!='/')return AVERROR(EINVAL); ++p; }
        }
        if(v[3]>v[4] || v[5]>v[6])return AVERROR(EINVAL);
        s->q[s->count++]=(CVQualifier){v[0]==360?0:v[0],v[1],v[2],v[3],v[4],v[5],v[6],v[7],v[8],v[9],v[10]};
        if(!*p)break;
        if(*p!='|' || !p[1])return AVERROR(EINVAL);
        ++p;
    }
    return 0;
}
static int slice(AVFilterContext *ctx,void *arg,int job,int jobs)
{
    const CVContext *s=ctx->priv;
    AVFrame *f=arg;
    const int hdr=f->format==AV_PIX_FMT_YUVA444P10LE;
    const int ia=hdr?0:2, ib=hdr?1:0, ic=hdr?2:1;
    for(int y=f->height*job/jobs;y<f->height*(job+1)/jobs;y++) {
        uint8_t *a=f->data[ia]+(ptrdiff_t)y*f->linesize[ia];
        uint8_t *b=f->data[ib]+(ptrdiff_t)y*f->linesize[ib];
        uint8_t *c=f->data[ic]+(ptrdiff_t)y*f->linesize[ic];
        for(int x=0;x<f->width;x++,a+=2,b+=2,c+=2) {
            uint16_t av=AV_RL16(a),bv=AV_RL16(b),cv=AV_RL16(c);
            cv_pixel(s->q,s->count,hdr,&av,&bv,&cv);
            AV_WL16(a,av); AV_WL16(b,bv); AV_WL16(c,cv);
        }
    }
    return 0;
}
static int filter_frame(AVFilterLink *in,AVFrame *f)
{
    AVFilterContext *ctx=in->dst;
    int ret=av_frame_make_writable(f);
    if(ret>=0)ret=ff_filter_execute(ctx,slice,f,NULL,FFMIN(f->height,ff_filter_get_nb_threads(ctx)));
    if(ret<0) { av_frame_free(&f); return ret; }
    return ff_filter_frame(ctx->outputs[0],f);
}
static const AVFilterPad cv_inputs[] = {
    { .name="default", .type=AVMEDIA_TYPE_VIDEO, .filter_frame=filter_frame },
};
const FFFilter ff_vf_cvqualifier = {
    .p.name="cvqualifier",
    .p.description=NULL_IF_CONFIG_SMALL("CrypticVideo ordered 16-bit RGB / 10-bit HDR HSL qualifier"),
    .p.priv_class=&cvqualifier_class,
    .p.flags=AVFILTER_FLAG_SLICE_THREADS | AVFILTER_FLAG_SUPPORT_TIMELINE_GENERIC,
    .priv_size=sizeof(CVContext),
    .init=init,
    FILTER_INPUTS(cv_inputs),
    FILTER_OUTPUTS(ff_video_default_filterpad),
    FILTER_PIXFMTS(AV_PIX_FMT_GBRAP16LE, AV_PIX_FMT_YUVA444P10LE),
};
