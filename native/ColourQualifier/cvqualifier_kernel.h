/* SPDX-License-Identifier: LGPL-2.1-or-later */
#ifndef CVQUALIFIER_KERNEL_H
#define CVQUALIFIER_KERNEL_H
#include <math.h>
#include <stdint.h>

typedef struct CVQualifier {
    double hue,width,feather,smin,smax,lmin,lmax,range,hshift,sscale,lshift;
} CVQualifier;
static inline double cv_min(double a,double b) { return a<b?a:b; }
static inline double cv_max(double a,double b) { return a>b?a:b; }
static inline double cv_clamp(double x,double lo,double hi) { return cv_min(hi,cv_max(lo,x)); }
static inline double cv_wrap(double x) { return x<0?x+360:x>=360?x-360:x; }
static inline double cv_range(double x,double lo,double hi,double f) {
    if(lo==0 && hi==1)return 1;
    if(f==0) return x>=lo&&x<=hi?1:0;
    return cv_min(lo==0?1:cv_clamp((x-lo+f)/f,0,1),hi==1?1:cv_clamp((hi-x+f)/f,0,1));
}
static inline double cv_channel(double h,double l,double c,double offset) {
    double k=offset+h/30;
    if(k>=12)k-=12;
    return l-c*cv_clamp(cv_min(k-3,9-k),-1,1);
}
/* Return zero for a zero-weight pixel; preserve the original code exactly. */
static inline int cv_adjust(const CVQualifier *q,double r,double g,double b,double *dr,double *dg,double *db) {
    double hi=cv_max(r,cv_max(g,b)),lo=cv_min(r,cv_min(g,b)),d=hi-lo,l=(hi+lo)*.5;
    double s=d>0?cv_clamp(d/cv_max(.000001,1-fabs(2*l-1)),0,1):0;
    double weight=cv_range(s,q->smin,q->smax,q->range)*cv_range(l,q->lmin,q->lmax,q->range);
    if(weight<=0)return 0;
    double h=d>0?cv_wrap(60*(hi==r?(g-b)/d:hi==g?2+(b-r)/d:4+(r-g)/d)):0;
    double dist=fabs(h-q->hue); dist=cv_min(dist,360-dist);
    if(q->width<180)weight*=q->feather==0?(dist<=q->width?1:0):cv_clamp((q->width+q->feather-dist)/q->feather,0,1);
    if(weight<=0)return 0;
    l=cv_clamp(l+q->lshift,0,1); s=cv_clamp(s*q->sscale,0,1); h=cv_wrap(h+q->hshift);
    double c=s*cv_min(l,1-l);
    *dr=weight*(cv_channel(h,l,c,0)-r); *dg=weight*(cv_channel(h,l,c,8)-g); *db=weight*(cv_channel(h,l,c,4)-b);
    return 1;
}
static inline uint16_t cv_code(double x,double max) { return (uint16_t)floor(cv_clamp(x,0,max)+.5); }
static inline void cv_pixel(const CVQualifier *q,int count,int hdr,uint16_t *a,uint16_t *b,uint16_t *c) {
    for(int i=0;i<count;i++) {
        double r,g,blue,dr,dg,db;
        if(hdr) {
            double y=(*a-64.0)/876,cb=(*b-512.0)/896,cr=(*c-512.0)/896;
            r=y+1.4746*cr; blue=y+1.8814*cb; g=(y-.2627*r-.0593*blue)/.678;
            if(cv_min(r,cv_min(g,blue))<-.000001||cv_max(r,cv_max(g,blue))>1.000001)continue;
            if(!cv_adjust(q+i,r,g,blue,&dr,&dg,&db))continue;
            double dy=.2627*dr+.678*dg+.0593*db;
            *a=cv_code(*a+876*dy,1023); *b=cv_code(*b+896*(db-dy)/1.8814,1023); *c=cv_code(*c+896*(dr-dy)/1.4746,1023);
        } else {
            r=*a/65535.0; g=*b/65535.0; blue=*c/65535.0;
            if(!cv_adjust(q+i,r,g,blue,&dr,&dg,&db))continue;
            *a=cv_code((r+dr)*65535,65535); *b=cv_code((g+dg)*65535,65535); *c=cv_code((blue+db)*65535,65535);
        }
    }
}
#endif
