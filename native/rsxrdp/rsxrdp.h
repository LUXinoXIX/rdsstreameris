/* rsxrdp – tenká C vrstva nad FreeRDP 3 pre RSX Portál (natívna RDP brána bez guacd/Linuxu). */
#ifndef RSXRDP_H
#define RSXRDP_H

#include <stdint.h>

#ifdef _WIN32
#define RSX_API __declspec(dllexport)
#define RSX_CALL __cdecl
#else
#define RSX_API __attribute__((visibility("default")))
#define RSX_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef void(RSX_CALL* rsx_paint_cb)(void* user, int32_t x, int32_t y, int32_t w, int32_t h);
typedef void(RSX_CALL* rsx_resize_cb)(void* user, int32_t w, int32_t h);
typedef void(RSX_CALL* rsx_clipboard_cb)(void* user, const char* utf8);
typedef void(RSX_CALL* rsx_pointer_cb)(void* user, int32_t hotx, int32_t hoty, int32_t w, int32_t h, const uint8_t* bgra);
typedef void(RSX_CALL* rsx_state_cb)(void* user, int32_t state, uint32_t code, const char* message);
/* Okno RemoteApp: op 0 = nové/zmenené, 1 = zrušené, 2 = identifikácia aplikácie (title = "appId|proces"),
 * 3 = aktívne okno a poradie (title = "aktívne;id1,id2,…", prvé navrchu; "-" = nezmenené). show = SW_* (0 skryté, 2 minimalizované, 3 maximalizované, 5 zobrazené). */
typedef void(RSX_CALL* rsx_window_cb)(void* user, int32_t op, uint32_t id, uint32_t owner, uint32_t style,
                                      uint32_t exstyle, int32_t show, int32_t x, int32_t y, int32_t w, int32_t h,
                                      const char* title_utf8);

/* Server posunul obsah obrazovky (napr. posúvanie zoznamu): oblasť (sx,sy,w,h) sa skopírovala na (dx,dy).
 * Cieľová oblasť sa už nehlási cez on_paint – stačí ju v prehliadači skopírovať. */
typedef void(RSX_CALL* rsx_copy_cb)(void* user, int32_t sx, int32_t sy, int32_t w, int32_t h, int32_t dx, int32_t dy);

/* Volanie čipovej karty (WinSCard) zo servera: req = požiadavka protokolu rsxscard, odpoveď zapísať do resp
 * (najviac resp_cap bajtov) a dĺžku do *resp_len. Volá sa z vlákna FreeRDP a smie blokovať najviac timeout_ms.
 * Vráti 0 = odpoveď je v resp, inak chyba prenosu (agent nebeží, prehliadač je odpojený). */
typedef int32_t(RSX_CALL* rsx_scard_cb)(void* user, const uint8_t* req, uint32_t req_len, uint8_t* resp,
                                        uint32_t resp_cap, uint32_t* resp_len, uint32_t timeout_ms);

typedef struct
{
	rsx_paint_cb on_paint;         /* zmenená oblasť framebufferu */
	rsx_resize_cb on_resize;       /* nová veľkosť plochy */
	rsx_clipboard_cb on_clipboard; /* text zo schránky servera */
	rsx_pointer_cb on_pointer;     /* tvar kurzora (BGRA, môže byť NULL = skryť) */
	rsx_state_cb on_state;         /* 1 = pripojené, 2 = odpojené (code = dôvod) */
	rsx_window_cb on_window;       /* zmena okna RemoteApp (môže byť NULL) */
	rsx_copy_cb on_copy;           /* posun obsahu obrazovky (ScrBlt) – môže byť NULL, potom sa hlási ako zmena */
	rsx_scard_cb on_scard;         /* presmerovanie čipovej karty (môže byť NULL) */
} rsx_callbacks;

typedef struct
{
	const char* host;
	int32_t port;
	const char* username;
	const char* domain;
	const char* password;
	int32_t width;
	int32_t height;
	const char* remote_app;      /* napr. "||RSX_Word"; NULL = celá plocha */
	const char* remote_app_args;
	const char* remote_app_dir;
	const char* security;        /* nla | tls | rdp | any */
	int32_t ignore_cert;
	const char* client_name;
	const char* drive_name;      /* NULL = bez disku */
	const char* drive_path;
	int32_t audio;               /* zatiaľ nevyužité */
	int32_t smartcard;           /* 1 = presmerovať čítačku kariet cez on_scard (len Windows, rsxscard.dll) */
} rsx_params;

RSX_API void* RSX_CALL rsx_create(const rsx_callbacks* cb, void* user);
/* Pripojí a spracúva udalosti až do odpojenia (volať vo vlastnom vlákne). Vráti 0 pri normálnom ukončení. */
RSX_API int32_t RSX_CALL rsx_run(void* h, const rsx_params* p);
RSX_API void RSX_CALL rsx_stop(void* h);
RSX_API void RSX_CALL rsx_free(void* h);

/* Prístup k framebufferu (BGRX 32 bit). Medzi lock/unlock ho FreeRDP nemení. */
RSX_API const uint8_t* RSX_CALL rsx_fb_lock(void* h, int32_t* width, int32_t* height, int32_t* stride);
RSX_API void RSX_CALL rsx_fb_unlock(void* h);

RSX_API void RSX_CALL rsx_mouse(void* h, int32_t x, int32_t y, int32_t buttons);
RSX_API void RSX_CALL rsx_key_scancode(void* h, uint32_t scancode, int32_t extended, int32_t down);
RSX_API void RSX_CALL rsx_key_unicode(void* h, uint32_t codepoint, int32_t down);
/* Nastaví stav prepínačov klávesnice na serveri (bity: 1 Scroll Lock, 2 Num Lock, 4 Caps Lock). */
RSX_API void RSX_CALL rsx_key_sync(void* h, uint32_t flags);
RSX_API void RSX_CALL rsx_resize(void* h, int32_t width, int32_t height);
RSX_API void RSX_CALL rsx_set_clipboard(void* h, const char* utf8);
/* Príkaz pre okno RemoteApp: 1 aktivovať, 2 minimalizovať, 3 maximalizovať, 4 obnoviť, 5 zavrieť. */
/* Spustí ďalšiu RemoteApp v existujúcom spojení (napr. "||RSX_Word"). 0 = odoslané. */
RSX_API int32_t RSX_CALL rsx_exec(void* h, const char* program, const char* args, const char* dir);
RSX_API void RSX_CALL rsx_window_command(void* h, uint32_t id, int32_t cmd);
RSX_API const char* RSX_CALL rsx_version(void);

#ifdef __cplusplus
}
#endif
#endif
