#include <stdint.h>
#include <assert.h>
#include <stddef.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdlib.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#include <uchar.h>
typedef struct { void **vt; unsigned iid; atomic_int refs; } obj;
typedef struct { uint16_t type,res1,res2,res3; int32_t size; uint32_t* data; } variant;
static int pid,started,stopped,packets,done;
static double clockBase;
static void *event;
static unsigned incref(obj *o) { return ++o->refs; }
static unsigned decref(obj *o) { return --o->refs; }
static int qi(obj *o,unsigned *id, void **dst) {
   *dst=0;
   if (*id!=o->iid && *id!=0) return 0x80004002;
   incref(o);
   *dst=o;
   return 0;
}
static int getbuffer(void *o, void **data, uint32_t *frames,uint32_t *flags,uint64_t* pos,uint64_t *qpc) {
   static unsigned char pcm[1920];
   if (packets==3){*frames=0;return 0x8890001;}
   *frames=480;
   *flags=(int[]){1,2,4}[packets];
   *pos=480*packets;
   *qpc=(uint64_t)((clockBase+packets*.01076)*1e7);
   *data=packets==1?NULL:memset(pcm,packets+1,1920);
   return 0;
}
static int releasebuffer(void *o, unsigned frames) { assert(frames==480); ++packets; return 0; }
static int nextsize(void *o, unsigned *frames) { *frames=packets<3 ? 480:0;return 0; }
static obj cap={(void*[]){qi,incref,decref,getbuffer,releasebuffer,nextsize},0xC8ADBD64,0};
static int init(void *o, int mode, unsigned flags, int64_t d, int64_t h, unsigned short*fmt, void*session) {
    assert(!mode && flags==0x80060000u && !d && !h && !session);
    assert(fmt[0]==1 && fmt[1]==2 && *(uint32_t*)(fmt+2)==48000 && *(uint32_t*)(fmt+4)==192000 && fmt[6]==4 && fmt[7]==16 && fmt[8]==0);
    return 0;
}
static int start(void*o){assert(!started); started++;return 0;}
static int stop(void*o){assert(started); stopped++;return 0;}
static int setevent(void*o, void *h){event=h;return 0;}
static int buffersize(void*o,unsigned*frames){*frames=480;return 0;}
static int getservice(void*o,unsigned*iid,void**target) {assert(*iid==cap.iid);*target=&cap;incref(&cap);return 0;}
static obj client={(void*[]){qi,incref,decref,init,buffersize,0,0,0,0,0,start,stop,0,setevent,getservice},0x1CB9AD4C,0};
static int getResult(void*o,int*hr,void**target){*hr=pid==500 ? 0x80004005:0;*target=*hr?NULL:&client;if(*target)incref(&client);return 0;}
static obj op={(void*[]){qi,incref,decref,getResult},0x72A22D78,0};
void* cb_thread(void*cb){
   obj *c=cb;
   usleep(15000);
   uint8_t agile[16]={0x94,0x2b,0xea,0x94,0xcc,0xe9,0xe0,0x49,0xc0,0xff,0xee,0x64,0xca,0x8f,0x5b,0x90};
   obj* a;
   assert(!((int(*)(void*,void*,void**))c->vt[0])(c,agile,(void**)&a));
   ((int(*)(void*))a->vt[2])(a);
   assert(!((int(*)(void*,void*))c->vt[3])(c,&op));
   ((int(*)(void*))c->vt[2])(c);
   done=1;
   return 0;
}
int ActivateAudioInterfaceAsync(char16_t* path, unsigned*iid, variant*p, obj*cb,void**out){
    assert(!memcmp(path,u"VAD\\Process_Loopback",sizeof(u"VAD\\Process_Loopback")));
    assert(*iid==client.iid && p->type==65 && p->size==12 && p->data[0]==1 && p->data[2]==0);
    pid=p->data[1];
    assert(pid==499 || pid==500);
    *out=&op; incref(&op);
    ((int(*)(void*))cb->vt[1])(cb);
    pthread_t thread;
    assert(!pthread_create(&thread,NULL,cb_thread,cb));
    pthread_detach(thread);
    return 0;
}
void* EventHandle(double now){clockBase=now;return event;}
int TestStatus(){printf("pid=%d packets=%d start=%d stop=%d refs=%d,%d,%d\n",pid,packets,started,stopped,op.refs,client.refs,cap.refs);return (pid==500 || (started==1 && stopped==1 && packets==3)) && !op.refs && !client.refs && !cap.refs && done;}
