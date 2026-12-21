#define NPL_BUILD
#include "NatterProxLink.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#include <cmath>
#include <cstring>
#include <cwchar>
#include <new>
#include <string>
#pragma comment(lib,"bcrypt.lib")

namespace {
constexpr unsigned mapBytes=65536,writer=64,control=32768;
struct Link {
    std::string game,name;
    unsigned char instance[16]{},nonce[16]{};
    HANDLE map=nullptr,mutex=nullptr;
    unsigned char* bytes=nullptr;
    uint64_t tick=0,heartbeat=0,lastHeartbeat=0;
    uint32_t flags=0;
};
template<class T> T read(const unsigned char* p){T value;std::memcpy(&value,p,sizeof(value));return value;}
template<class T> void write(unsigned char* p,T value){std::memcpy(p,&value,sizeof(value));}
bool empty(const unsigned char* p,size_t n){for(size_t i=0;i<n;i++)if(p[i])return false;return true;}
bool hash(const char* value,unsigned char* result){
    BCRYPT_ALG_HANDLE algorithm=nullptr;
    if(BCryptOpenAlgorithmProvider(&algorithm,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0)return false;
    const auto status=BCryptHash(algorithm,nullptr,0,reinterpret_cast<PUCHAR>(const_cast<char*>(value)),static_cast<ULONG>(std::strlen(value)),result,32);
    BCryptCloseAlgorithmProvider(algorithm,0);return status>=0;
}
bool idChar(char c){return c>='a'&&c<='z'||c>='0'&&c<='9'||c=='.'||c=='-';}
bool validId(const char* value){
    if(!value)return false;size_t n=strnlen_s(value,96);if(n<3||n>95||value[0]<'a'||value[0]>'z')return false;
    for(size_t i=0;i<n;i++)if(!idChar(value[i]))return false;return true;
}
bool validUtf8(const char* text,size_t maximum,bool allowEmpty){
    if(!text)return allowEmpty;size_t n=strnlen_s(text,maximum+1);
    if((!allowEmpty&&!n)||n>maximum)return false;
    for(size_t i=0;i<n;i++)if(static_cast<unsigned char>(text[i])<32||text[i]==127)return false;
    return n==0||MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,text,static_cast<int>(n),nullptr,0)>0;
}
bool validTag(const char* value){
    if(!value)return true;size_t n=strnlen_s(value,25);if(n>24)return false;
    for(size_t i=0;i<n;i++){char c=value[i];if(!(c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='-'))return false;}return true;
}
bool validPose(const double* p){
    if(!p)return false;for(int i=0;i<9;i++)if(!std::isfinite(p[i])||std::abs(p[i])>1e12)return false;
    const double f=std::sqrt(p[3]*p[3]+p[4]*p[4]+p[5]*p[5]),u=std::sqrt(p[6]*p[6]+p[7]*p[7]+p[8]*p[8]);
    return std::abs(f-1)<=.01&&std::abs(u-1)<=.01&&std::abs(p[3]*p[6]+p[4]*p[7]+p[5]*p[8])<=.02;
}
bool lock(HANDLE mutex){DWORD r=WaitForSingleObject(mutex,0);return r==WAIT_OBJECT_0||r==WAIT_ABANDONED;}
bool sameHost(const Link& l){return l.bytes&&std::memcmp(l.bytes,"NPL1",4)==0&&read<uint32_t>(l.bytes+4)==1&&read<uint32_t>(l.bytes+8)==mapBytes&&std::memcmp(l.bytes+16,l.nonce,16)==0;}
bool owns(const Link& l){return sameHost(l)&&std::memcmp(l.bytes+72,l.instance,16)==0;}
void release(Link& l){
    if(l.bytes&&l.mutex&&lock(l.mutex)){
        if(owns(l)){
            auto seq=reinterpret_cast<volatile LONG*>(l.bytes+writer);InterlockedExchange(seq,1);MemoryBarrier();
            std::memset(l.bytes+writer+4,0,control-writer-4);MemoryBarrier();InterlockedExchange(seq,0);
        }
        ReleaseMutex(l.mutex);
    }
    if(l.bytes)UnmapViewOfFile(l.bytes);if(l.map)CloseHandle(l.map);if(l.mutex)CloseHandle(l.mutex);
    l.bytes=nullptr;l.map=nullptr;l.mutex=nullptr;l.tick=0;l.heartbeat=0;l.lastHeartbeat=0;
}
struct Grant {uint32_t state=0,caps=0;uint64_t generation=0,tick=0;bool echo=false;};
bool getGrant(const Link& l,Grant& g){
    if(!sameHost(l))return false;
    uint32_t before=read<uint32_t>(l.bytes+control);if(!before||(before&1))return false;MemoryBarrier();
    g.state=read<uint32_t>(l.bytes+32772);g.echo=std::memcmp(l.bytes+32776,l.instance,16)==0;
    g.generation=read<uint64_t>(l.bytes+32792);g.caps=read<uint32_t>(l.bytes+32800);g.tick=read<uint64_t>(l.bytes+32808);MemoryBarrier();
    return before==read<uint32_t>(l.bytes+control);
}
void publish(Link& l,uint32_t flags,uint64_t grant,const unsigned char* context,const double* pose,int32_t self,
    const char* team,const char* radio,const NPL_RosterEntry* members,uint32_t count){
    auto s=reinterpret_cast<volatile LONG*>(l.bytes+writer);uint32_t seq=read<uint32_t>(l.bytes+writer);if(seq&1)seq++;
    InterlockedExchange(s,static_cast<LONG>(seq+1));MemoryBarrier();
    std::memset(l.bytes+writer+4,0,control-writer-4);
    write<uint32_t>(l.bytes+68,flags);std::memcpy(l.bytes+72,l.instance,16);write<uint32_t>(l.bytes+88,GetCurrentProcessId());
    write<uint64_t>(l.bytes+96,++l.tick);write<uint16_t>(l.bytes+108,static_cast<uint16_t>(l.game.size()));write<uint16_t>(l.bytes+110,static_cast<uint16_t>(l.name.size()));
    std::memcpy(l.bytes+112,l.game.data(),l.game.size());std::memcpy(l.bytes+208,l.name.data(),l.name.size());
    if(flags&1){
        write<uint32_t>(l.bytes+92,static_cast<uint32_t>(self));write<uint32_t>(l.bytes+104,count);
        if(context)std::memcpy(l.bytes+304,context,32);std::memcpy(l.bytes+336,pose,72);
        if(team)std::memcpy(l.bytes+408,team,std::strlen(team));if(radio)std::memcpy(l.bytes+433,radio,std::strlen(radio));
        if(count)std::memcpy(l.bytes+464,members,count*sizeof(NPL_RosterEntry));write<uint64_t>(l.bytes+10544,grant);
    }
    MemoryBarrier();uint32_t even=seq+2;if(!even)even=2;InterlockedExchange(s,static_cast<LONG>(even));
}
bool claim(Link& l,uint32_t flags){
    for(unsigned slot=0;slot<16;slot++){
        wchar_t name[64],mutexName[72];swprintf_s(name,64,L"Local\\NatterProxLink-v1-%02u",slot);swprintf_s(mutexName,72,L"%ls-writer",name);
        HANDLE map=OpenFileMappingW(FILE_MAP_READ|FILE_MAP_WRITE,FALSE,name);if(!map)continue;
        HANDLE mutex=OpenMutexW(SYNCHRONIZE|MUTEX_MODIFY_STATE,FALSE,mutexName);
        auto bytes=static_cast<unsigned char*>(MapViewOfFile(map,FILE_MAP_READ|FILE_MAP_WRITE,0,0,mapBytes));
        bool locked=mutex&&bytes&&lock(mutex);
        if(locked&&std::memcmp(bytes,"NPL1",4)==0&&read<uint32_t>(bytes+4)==1&&read<uint32_t>(bytes+8)==mapBytes&&
            read<uint32_t>(bytes+12)==slot&&!empty(bytes+16,16)&&empty(bytes+72,16)){
            l.map=map;l.mutex=mutex;l.bytes=bytes;std::memcpy(l.nonce,bytes+16,16);
            Grant grant;if(getGrant(l,grant)&&grant.tick){l.heartbeat=grant.tick;l.lastHeartbeat=GetTickCount64();publish(l,flags,0,nullptr,nullptr,0,nullptr,nullptr,nullptr,0);ReleaseMutex(mutex);return true;}
            l.map=nullptr;l.mutex=nullptr;l.bytes=nullptr;
        }
        if(locked)ReleaseMutex(mutex);if(bytes)UnmapViewOfFile(bytes);if(mutex)CloseHandle(mutex);CloseHandle(map);
    }
    return false;
}
}

extern "C" void* NPL_CALL NatterProxLink_Open(const char* game,const char* name){
    if(!validId(game)||!validUtf8(name,72,false)||name[0]==' '||name[std::strlen(name)-1]==' ')return nullptr;
    auto l=new(std::nothrow) Link;if(!l)return nullptr;
    if(BCryptGenRandom(nullptr,l->instance,16,BCRYPT_USE_SYSTEM_PREFERRED_RNG)<0||empty(l->instance,16)){delete l;return nullptr;}
    try{l->game=game;l->name=name;}catch(...){delete l;return nullptr;}return l;
}
extern "C" int NPL_CALL NatterProxLink_Update(void* handle,const char* matchId,int32_t self,const double* pose,const char* team,const char* radio,const NPL_RosterEntry* members,uint32_t count){
    auto l=static_cast<Link*>(handle);if(!l)return -1;
    bool context=matchId&&*matchId,roster=self>0;
    if(!validPose(pose)||!validTag(team)||!validTag(radio)||!validUtf8(matchId,512,true)||self<0||count>63||
       (!roster&&count)||roster&&!context||count&&!members){NatterProxLink_Clear(handle);return -1;}
    for(uint32_t i=0;i<count;i++){
        const auto& m=members[i];if(!m.playerId||m.playerId>INT32_MAX||m.playerId==static_cast<uint32_t>(self)||m.reserved||
            !validPose(m.pose)||!validTag(m.team)||!validTag(m.radio)||!empty(reinterpret_cast<const unsigned char*>(m.team+std::strlen(m.team)),25-std::strlen(m.team))||!empty(reinterpret_cast<const unsigned char*>(m.radio+std::strlen(m.radio)),25-std::strlen(m.radio))||!empty(m.padding,sizeof(m.padding))||!empty(m.tail,sizeof(m.tail))||
            !std::isfinite(m.occlusion)||m.occlusion<0||m.occlusion>1||!std::isfinite(m.reverb)||m.reverb<0||m.reverb>1){NatterProxLink_Clear(handle);return -1;}
        for(uint32_t j=0;j<i;j++)if(m.playerId==members[j].playerId){NatterProxLink_Clear(handle);return -1;}
    }
    unsigned char digest[32]{};if(context&&!hash(matchId,digest)){NatterProxLink_Clear(handle);return -1;}
    l->flags=(context?2u:0u)|(roster?4u:0u);
    if(!l->bytes&&!claim(*l,l->flags))return 0;
    if(!sameHost(*l)||!owns(*l)){release(*l);return 0;}
    Grant grant;if(!getGrant(*l,grant))return 0;
    auto now=GetTickCount64();if(grant.tick!=l->heartbeat){l->heartbeat=grant.tick;l->lastHeartbeat=now;}
    if(now-l->lastHeartbeat>2000){release(*l);return 0;}
    if(!lock(l->mutex))return 0;
    int result=0;
    if(owns(*l)){
        bool active=getGrant(*l,grant)&&grant.echo&&grant.state==2&&grant.generation&&(grant.caps&1)&&(grant.caps&(roster?2:4));
        if(active){
            NPL_RosterEntry sanitized[63];const NPL_RosterEntry* output=members;
            if(count&&!(grant.caps&8)){std::memcpy(sanitized,members,count*sizeof(NPL_RosterEntry));for(uint32_t i=0;i<count;i++){sanitized[i].occlusion=0;sanitized[i].reverb=0;}output=sanitized;}
            publish(*l,l->flags|1,grant.generation,context?digest:nullptr,pose,self,team,radio,output,count);result=1;
        }
        else publish(*l,l->flags,0,nullptr,nullptr,0,nullptr,nullptr,nullptr,0);
    }
    ReleaseMutex(l->mutex);return result;
}
extern "C" void NPL_CALL NatterProxLink_Clear(void* handle){
    auto l=static_cast<Link*>(handle);if(!l||!l->bytes||!lock(l->mutex))return;
    if(owns(*l))publish(*l,l->flags,0,nullptr,nullptr,0,nullptr,nullptr,nullptr,0);
    ReleaseMutex(l->mutex);
}
extern "C" void NPL_CALL NatterProxLink_Close(void* handle){auto l=static_cast<Link*>(handle);if(l){release(*l);delete l;}}
