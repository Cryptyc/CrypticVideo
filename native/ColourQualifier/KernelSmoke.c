/* SPDX-License-Identifier: LGPL-2.1-or-later */
#include "cvqualifier_kernel.h"
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
static void require(int ok,const char *reason) { if(!ok) { fprintf(stderr,"%s\n",reason); exit(1); } }
int main(void) {
    CVQualifier q[4]={{0,20,0,.2,1,0,1,.05,120,1,0},
        {120,20,0,.2,1,0,1,.05,120,1,0},
        {240,20,0,.2,1,0,1,.05,120,1,0},
        {0,20,0,.2,1,0,1,.05,120,1,0}};
    uint16_t r=65535,g=0,b=0;
    cv_pixel(q,2,0,&r,&g,&b);
    require(r==0&&g==0&&b==65535,"ordered red->green->blue failed");
    r=128;g=960;b=960;cv_pixel(q,4,1,&r,&g,&b);
    require(r==128&&g==960&&b==960,"extended HDR changed");
    r=300;g=b=512;cv_pixel(q,4,1,&r,&g,&b);
    require(r==300&&g==512&&b==512,"neutral HDR changed");
    CVQualifier all={0,180,0,0,1,0,1,0,0,0,0};
    r=65535;g=b=0;cv_pixel(&all,1,0,&r,&g,&b);
    require(r==32768&&g==32768&&b==32768,"desaturation failed");
    unsigned seed=1; uint32_t checksum=0; clock_t start=clock();
    for(int i=0;i<960*540;i++) {
        seed=1664525u*seed+1013904223u;r=(uint16_t)(seed>>16);
        seed=1664525u*seed+1013904223u;g=(uint16_t)(seed>>16);
        seed=1664525u*seed+1013904223u;b=(uint16_t)(seed>>16);
        cv_pixel(q,4,0,&r,&g,&b);checksum+=r+g+b;
    }
    printf("PASS compiled kernel; 960x540 four slots: %.1f ms CPU, checksum %u\n",
        1000.0*(clock()-start)/CLOCKS_PER_SEC,checksum);
    return 0;
}
