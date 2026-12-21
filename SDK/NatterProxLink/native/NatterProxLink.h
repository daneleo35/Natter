#pragma once
#include <stdint.h>

#if defined(_WIN32)
#define NPL_CALL __cdecl
#if defined(NPL_BUILD)
#define NPL_API __declspec(dllexport)
#else
#define NPL_API __declspec(dllimport)
#endif
#else
#define NPL_CALL
#define NPL_API
#endif

#ifdef __cplusplus
extern "C" {
#endif
#pragma pack(push,1)
typedef struct NPL_RosterEntry {
    uint32_t playerId, reserved;
    double pose[9];
    char team[25], radio[25];
    uint8_t padding[6];
    double occlusion, reverb;
    uint8_t tail[8];
} NPL_RosterEntry;
#pragma pack(pop)

/* The handle owns a single writer instance. Call from one game worker thread. */
NPL_API void* NPL_CALL NatterProxLink_Open(const char* gameIdUtf8,const char* displayNameUtf8);
/* -1 invalid input, 0 offer/unavailable, 1 published an approved active sample. */
NPL_API int NPL_CALL NatterProxLink_Update(void* handle,const char* matchIdUtf8,int32_t selfId,
    const double* pose9,const char* teamAscii,const char* radioAscii,const NPL_RosterEntry* members,uint32_t count);
NPL_API void NPL_CALL NatterProxLink_Clear(void* handle);
NPL_API void NPL_CALL NatterProxLink_Close(void* handle);
#ifdef __cplusplus
}
static_assert(sizeof(NPL_RosterEntry)==160,"NatterProxLink roster ABI");
#endif
