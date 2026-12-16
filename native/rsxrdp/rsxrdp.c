/*
 * rsxrdp – tenká C vrstva nad FreeRDP 3 pre RSX Portál.
 * Pripojí sa na RD Session Host (aj RemoteApp), vykresľuje do framebufferu (GDI) a cez callbacky
 * oznamuje zmeny, kurzor a schránku. Riadiaca .NET vrstva z framebufferu robí obraz pre prehliadač.
 * Licencia FreeRDP: Apache 2.0.
 */
#include "rsxrdp.h"

#define RSX_TAG "com.rsx.rdp"

#include <string.h>
#include <stdlib.h>

#include <winpr/crt.h>
#include <winpr/synch.h>
#include <winpr/string.h>
#include <winpr/crypto.h>
#include <winpr/ssl.h>
#include <winpr/sysinfo.h>
#include <winpr/interlocked.h>
#include <freerdp/freerdp.h>
#include <freerdp/log.h>
#include <inttypes.h>
#include <freerdp/client.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/graphics.h>
#include <freerdp/codec/color.h>
#include <freerdp/channels/channels.h>
#include <freerdp/client/channels.h>
#include <freerdp/client/cmdline.h>
#include <freerdp/client/rail.h>
#include <freerdp/client/cliprdr.h>
#include <freerdp/client/disp.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/channels/rail.h>
#include <freerdp/channels/cliprdr.h>
#include <freerdp/channels/disp.h>
#include <freerdp/scancode.h>
#include <freerdp/input.h>
#include <freerdp/error.h>
#include <freerdp/event.h>
#include <freerdp/version.h>
#include <freerdp/transport_io.h>
#include <freerdp/svc.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/codec/color.h>

#define CF_UNICODETEXT_ID 13

typedef struct
{
	rdpPointer pointer;
	BYTE* bgra;
} rsxPointer;

typedef struct
{
	rdpClientContext common;
	rsx_callbacks cb;
	void* user;
	CRITICAL_SECTION fb_lock;
	BOOL paint_open; /* BeginPaint drží fb_lock; EndPaint ho pustí len ak bol naozaj vzatý */
	CRITICAL_SECTION input_lock;
	HANDLE stop_event;
	RailClientContext* rail;
	CliprdrClientContext* cliprdr;
	DispClientContext* disp;
	int32_t last_buttons;
	char* local_clip; /* UTF-8 text, ktorý ponúkame serveru */
	CRITICAL_SECTION clip_lock;
	BOOL connected;
	/* Opakované spustenie RemoteApp, keď server ešte nemá pripravenú reláciu
	 * (napr. rýchle opätovné pripojenie do odpojenej/končiacej relácie). */
	int rail_retries;
	UINT64 rail_retry_at;
	/* Požiadavka na úplné prekreslenie (Refresh Rect). V režime RemoteApp server po zmene veľkosti
	 * alebo po prevzatí relácie okná sám neprekreslí, takže by vo framebuffri ostali čierne plochy. */
	volatile LONG refresh_pending;
	UINT64 refresh_at;
	/* druhé prekreslenie po zmene veľkosti (napr. prechod na celú obrazovku): server po reaktivácii
	 * niekedy dokreslí okná až s oneskorením, prvé prekreslenie by zachytilo polovičný stav */
	UINT64 refresh_followup_at;
	UINT32 remax_ids[16];
	size_t remax_count;
	UINT64 remax_at;
	BOOL work_area_pending;
	/* HiDef RemoteApp: server posiela každé okno ako samostatnú RDPGFX plochu; skladáme ich do framebuffra
	 * podľa polohy okien z window orders. */
	RdpgfxClientContext* gfx;
	CRITICAL_SECTION win_lock;
	struct rsxWindow
	{
		UINT64 id;
		INT32 x, y;
		UINT32 w, h;
		BOOL visible;
		BOOL used;
		UINT32 owner, style, exstyle, show;
		char title[256];
	} windows[128];
	volatile LONG recompose_pending;
	/* Podporované kreslené príkazy klienta pred vyjednaním (pozri rsx_write_pdu). */
	BYTE order_support_default[32];
	BOOL order_patch;
	/* Presmerovanie čipovej karty: vlastná kópia rsxscard.dll pre toto spojenie (pozri rsx_scard_setup). */
	HMODULE scard_module;
	WCHAR scard_path[MAX_PATH];
} rsxContext;

#define RSX_RAIL_MAX_RETRIES 6
#define RSX_RAIL_RETRY_DELAY_MS 1500

static rsxContext* ctx_of(rdpContext* c)
{
	return (rsxContext*)c;
}

/* Naplánuje úplné prekreslenie o delay_ms (vykoná sa v hlavnej slučke rsx_run). */
static void rsx_schedule_refresh(rsxContext* ctx, UINT32 delay_ms)
{
	UINT64 at = GetTickCount64() + delay_ms;
	if (!ctx->refresh_pending || at < ctx->refresh_at)
		ctx->refresh_at = at;
	InterlockedExchange(&ctx->refresh_pending, 1);
}

static void rsx_do_refresh(rsxContext* ctx)
{
	rdpContext* context = &ctx->common.context;
	rdpGdi* gdi = context->gdi;
	if (!gdi || !context->update || !context->update->RefreshRect)
		return;
	RECTANGLE_16 area = { 0 };
	area.left = 0;
	area.top = 0;
	area.right = (UINT16)(gdi->width > 0 ? gdi->width - 1 : 0);
	area.bottom = (UINT16)(gdi->height > 0 ? gdi->height - 1 : 0);
	WLog_INFO(RSX_TAG, "requesting full refresh %" PRIu16 "x%" PRIu16, (UINT16)(area.right + 1), (UINT16)(area.bottom + 1));
	EnterCriticalSection(&ctx->input_lock);
	if (!context->update->RefreshRect(context, 1, &area))
		WLog_WARN(RSX_TAG, "RefreshRect failed");
	LeaveCriticalSection(&ctx->input_lock);
}

/* Pošle serveru RemoteApp pracovnú plochu podľa aktuálnej veľkosti (aby okná neboli mimo obrazu). */
static void rsx_send_work_area(rsxContext* ctx)
{
	rdpGdi* gdi = ctx->common.context.gdi;
	if (!ctx->rail || !ctx->rail->ClientSystemParam || !gdi)
		return;
	RAIL_SYSPARAM_ORDER sp = { 0 };
	sp.params = SPI_MASK_SET_WORK_AREA;
	sp.workArea.left = 0;
	sp.workArea.top = 0;
	sp.workArea.right = (UINT16)gdi->width;
	sp.workArea.bottom = (UINT16)gdi->height;
	EnterCriticalSection(&ctx->input_lock);
	UINT rc = ctx->rail->ClientSystemParam(ctx->rail, &sp);
	LeaveCriticalSection(&ctx->input_lock);
	WLog_INFO(RSX_TAG, "RAIL work area %" PRIu32 "x%" PRIu32 " -> 0x%08" PRIx32, gdi->width, gdi->height, rc);
}

/* Maximalizované okná server po zmene pracovnej plochy zvyčajne prispôsobí sám. Až keď ani po chvíli
 * nesedia (ostali v starej veľkosti v rohu), ich obnovíme a o chvíľu znova maximalizujeme.
 * Kontrola hneď po zmene by zachytila ešte starú veľkosť a zbytočné obnovenie by okno zmenšilo. */
static void rsx_check_maximized(rsxContext* ctx)
{
	rdpGdi* gdi = ctx->common.context.gdi;
	if (!ctx->rail || !ctx->rail->ClientSystemCommand || !gdi)
		return;
	size_t n = 0;
	EnterCriticalSection(&ctx->win_lock);
	for (size_t i = 0; i < ARRAYSIZE(ctx->windows) && n < ARRAYSIZE(ctx->remax_ids); i++)
	{
		const struct rsxWindow* w = &ctx->windows[i];
		if (!w->used || w->show != 3 /* SW_SHOWMAXIMIZED */)
			continue;
		const INT64 dw = (INT64)w->w - (INT64)gdi->width, dh = (INT64)w->h - (INT64)gdi->height;
		if (dw > 32 || dw < -8 || dh > 64 || dh < -64)
			ctx->remax_ids[n++] = (UINT32)w->id;
	}
	LeaveCriticalSection(&ctx->win_lock);
	if (n == 0)
		return;
	EnterCriticalSection(&ctx->input_lock);
	for (size_t i = 0; i < n; i++)
	{
		RAIL_SYSCOMMAND_ORDER sc = { 0 };
		sc.windowId = ctx->remax_ids[i];
		sc.command = SC_RESTORE;
		(void)ctx->rail->ClientSystemCommand(ctx->rail, &sc);
		WLog_INFO(RSX_TAG, "RAIL window 0x%08" PRIx32 " does not fit new work area, re-maximizing", ctx->remax_ids[i]);
	}
	LeaveCriticalSection(&ctx->input_lock);
	ctx->remax_count = n;
	ctx->remax_at = GetTickCount64() + 400;
}

static void rsx_finish_remaximize(rsxContext* ctx)
{
	const size_t n = ctx->remax_count;
	ctx->remax_count = 0;
	ctx->remax_at = 0;
	if (!ctx->rail || !ctx->rail->ClientSystemCommand)
		return;
	EnterCriticalSection(&ctx->input_lock);
	for (size_t i = 0; i < n; i++)
	{
		RAIL_SYSCOMMAND_ORDER sc = { 0 };
		sc.windowId = ctx->remax_ids[i];
		sc.command = SC_MAXIMIZE;
		(void)ctx->rail->ClientSystemCommand(ctx->rail, &sc);
	}
	LeaveCriticalSection(&ctx->input_lock);
	rsx_schedule_refresh(ctx, 300);
}

/* ---------------- Grafika ---------------- */

static BOOL rsx_begin_paint(rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	rdpGdi* gdi = context->gdi;
	EnterCriticalSection(&ctx->fb_lock);
	ctx->paint_open = TRUE;
	gdi->primary->hdc->hwnd->invalid->null = TRUE;
	gdi->primary->hdc->hwnd->ninvalid = 0;
	return TRUE;
}

static BOOL rsx_end_paint(rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	rdpGdi* gdi = context->gdi;
	/* FreeRDP volá EndPaint aj bez BeginPaint (napr. gdi_resize_ex pri zmene veľkosti). Bez tejto kontroly
	 * by sme pustili fb_lock, ktorý nedržíme, a čítanie framebuffera by bežalo súčasne s jeho realokáciou. */
	if (!ctx->paint_open)
		return TRUE;
	ctx->paint_open = FALSE;
	HGDI_RGN inv = gdi->primary->hdc->hwnd->invalid;
	int32_t x = 0, y = 0, w = 0, h = 0;
	BOOL dirty = !inv->null;
	if (dirty)
	{
		x = inv->x;
		y = inv->y;
		w = inv->w;
		h = inv->h;
	}
	LeaveCriticalSection(&ctx->fb_lock);
	if (dirty && w > 0 && h > 0 && ctx->cb.on_paint)
		ctx->cb.on_paint(ctx->user, x, y, w, h);
	return TRUE;
}

static BOOL rsx_desktop_resize(rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	rdpSettings* s = context->settings;
	UINT32 w = freerdp_settings_get_uint32(s, FreeRDP_DesktopWidth);
	UINT32 h = freerdp_settings_get_uint32(s, FreeRDP_DesktopHeight);
	EnterCriticalSection(&ctx->fb_lock);
	BOOL ok = gdi_resize(context->gdi, w, h);
	LeaveCriticalSection(&ctx->fb_lock);
	WLog_INFO(RSX_TAG, "desktop resize %" PRIu32 "x%" PRIu32 " (%s)", w, h, ok ? "ok" : "failed");
	if (ok && ctx->cb.on_resize)
		ctx->cb.on_resize(ctx->user, (int32_t)w, (int32_t)h);
	if (ok)
	{
		ctx->work_area_pending = TRUE;
		rsx_schedule_refresh(ctx, 300);
		ctx->refresh_followup_at = GetTickCount64() + 1500;
	}
	return ok;
}

/* ---------------- Kurzor ---------------- */

static BOOL rsx_pointer_new(rdpContext* context, rdpPointer* pointer)
{
	rsxPointer* p = (rsxPointer*)pointer;
	size_t size = (size_t)pointer->width * pointer->height * 4;
	if (size == 0)
		return TRUE;
	p->bgra = (BYTE*)winpr_aligned_malloc(size, 16);
	if (!p->bgra)
		return FALSE;
	if (!freerdp_image_copy_from_pointer_data(p->bgra, PIXEL_FORMAT_BGRA32, 0, 0, 0, pointer->width, pointer->height,
	                                          pointer->xorMaskData, pointer->lengthXorMask, pointer->andMaskData,
	                                          pointer->lengthAndMask, pointer->xorBpp, &context->gdi->palette))
	{
		winpr_aligned_free(p->bgra);
		p->bgra = NULL;
		return FALSE;
	}
	return TRUE;
}

static void rsx_pointer_free(rdpContext* context, rdpPointer* pointer)
{
	rsxPointer* p = (rsxPointer*)pointer;
	WINPR_UNUSED(context);
	if (p->bgra)
		winpr_aligned_free(p->bgra);
	p->bgra = NULL;
}

static BOOL rsx_pointer_set(rdpContext* context, rdpPointer* pointer)
{
	rsxContext* ctx = ctx_of(context);
	rsxPointer* p = (rsxPointer*)pointer;
	if (ctx->cb.on_pointer && p->bgra)
		ctx->cb.on_pointer(ctx->user, (int32_t)pointer->xPos, (int32_t)pointer->yPos, (int32_t)pointer->width,
		                   (int32_t)pointer->height, p->bgra);
	return TRUE;
}

static BOOL rsx_pointer_set_null(rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	if (ctx->cb.on_pointer)
		ctx->cb.on_pointer(ctx->user, 0, 0, 0, 0, NULL);
	return TRUE;
}

static BOOL rsx_pointer_set_default(rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	if (ctx->cb.on_pointer)
		ctx->cb.on_pointer(ctx->user, -1, -1, 0, 0, NULL);
	return TRUE;
}

static BOOL rsx_pointer_set_position(rdpContext* context, UINT32 x, UINT32 y)
{
	WINPR_UNUSED(context);
	WINPR_UNUSED(x);
	WINPR_UNUSED(y);
	return TRUE;
}

/* ---------------- RemoteApp (RAIL) ---------------- */

/* MS-RDPERP 1.3.2.1: klient MUSÍ odpovedať vlastným Handshake PDU. Bez neho server síce aplikáciu spustí,
 * ale neposiela okenné informácie (Window orders) – žiadne zoznamy okien, minimalizácia ani dialógy. */
static UINT rsx_rail_send_client_handshake(RailClientContext* rail)
{
	rsxContext* ctx = (rsxContext*)rail->custom;
	RAIL_HANDSHAKE_ORDER hs = { 0 };
	hs.buildNumber = freerdp_settings_get_uint32(ctx->common.context.settings, FreeRDP_ClientBuild);
	if (hs.buildNumber == 0)
		hs.buildNumber = 0x00001DB0;
	const UINT rc = rail->ClientHandshake ? rail->ClientHandshake(rail, &hs) : ERROR_INTERNAL_ERROR;
	WLog_INFO(RSX_TAG, "RAIL client handshake (build %" PRIu32 ") -> 0x%08" PRIx32, hs.buildNumber, rc);
	return rc;
}

static UINT rsx_rail_server_handshake(RailClientContext* rail, const RAIL_HANDSHAKE_ORDER* h)
{
	WLog_INFO(RSX_TAG, "RAIL handshake (build %" PRIu32 ") - starting RemoteApp", h->buildNumber);
	const UINT rc = rsx_rail_send_client_handshake(rail);
	if (rc != CHANNEL_RC_OK)
		return rc;
	return client_rail_server_start_cmd(rail);
}

static UINT rsx_rail_server_handshake_ex(RailClientContext* rail, const RAIL_HANDSHAKE_EX_ORDER* h)
{
	WLog_INFO(RSX_TAG, "RAIL handshake ex (build %" PRIu32 ", flags 0x%08" PRIx32 ") - starting RemoteApp", h->buildNumber,
	          h->railHandshakeFlags);
	const UINT rc = rsx_rail_send_client_handshake(rail);
	if (rc != CHANNEL_RC_OK)
		return rc;
	return client_rail_server_start_cmd(rail);
}

static UINT rsx_rail_exec_result(RailClientContext* rail, const RAIL_EXEC_RESULT_ORDER* r)
{
	rsxContext* ctx = (rsxContext*)rail->custom;
	WLog_INFO(RSX_TAG, "RAIL exec result: %" PRIu16 " (raw 0x%08" PRIx32 ")", r->execResult, r->rawResult);
	{
		rdpSettings* st = ctx->common.context.settings;
		WLog_INFO(RSX_TAG, "RAIL settings: mode=%d supportLevel=0x%08" PRIx32 " wndSupportLevel=0x%08" PRIx32 " hidef=%d gfx=%d",
		          freerdp_settings_get_bool(st, FreeRDP_RemoteApplicationMode),
		          freerdp_settings_get_uint32(st, FreeRDP_RemoteApplicationSupportLevel),
		          freerdp_settings_get_uint32(st, FreeRDP_RemoteWndSupportLevel),
		          freerdp_settings_get_bool(st, FreeRDP_HiDefRemoteApp), ctx->gfx != NULL);
	}
	if (r->execResult == RAIL_EXEC_S_OK)
	{
		ctx->rail_retries = 0;
		ctx->rail_retry_at = 0;
		rsx_schedule_refresh(ctx, 500);
		return CHANNEL_RC_OK;
	}
	if ((r->execResult == RAIL_EXEC_E_HOOK_NOT_LOADED || r->execResult == RAIL_EXEC_E_SESSION_LOCKED) &&
	    ctx->rail_retries < RSX_RAIL_MAX_RETRIES)
	{
		ctx->rail_retries++;
		ctx->rail_retry_at = GetTickCount64() + RSX_RAIL_RETRY_DELAY_MS;
		WLog_INFO(RSX_TAG, "RAIL server not ready, retrying RemoteApp start (%d/%d)", ctx->rail_retries,
		          RSX_RAIL_MAX_RETRIES);
		return CHANNEL_RC_OK;
	}
	{
		if (ctx->cb.on_state)
			ctx->cb.on_state(ctx->user, 3, r->execResult, "RemoteApp sa nepodarilo spustiť");
		freerdp_abort_connect_context(&ctx->common.context);
	}
	return CHANNEL_RC_OK;
}

/* ---------------- Okná RemoteApp (window orders) ---------------- */

static struct rsxWindow* rsx_find_window(rsxContext* ctx, UINT64 id, BOOL create)
{
	struct rsxWindow* free_slot = NULL;
	for (size_t i = 0; i < ARRAYSIZE(ctx->windows); i++)
	{
		if (ctx->windows[i].used && ctx->windows[i].id == id)
			return &ctx->windows[i];
		if (!ctx->windows[i].used && !free_slot)
			free_slot = &ctx->windows[i];
	}
	if (create && free_slot)
	{
		memset(free_slot, 0, sizeof(*free_slot));
		free_slot->used = TRUE;
		free_slot->id = id;
		free_slot->visible = TRUE;
		return free_slot;
	}
	return NULL;
}

/* Skopíruje časti plochy okna do framebuffra (volá sa pod gfx->mux). Vracia zasiahnutý obdĺžnik. */
static BOOL rsx_blit_window_surface(rsxContext* ctx, gdiGfxSurface* surface, BOOL whole, RECTANGLE_16* out)
{
	rdpGdi* gdi = ctx->common.context.gdi;
	if (!gdi || !surface || !surface->data)
		return FALSE;
	EnterCriticalSection(&ctx->win_lock);
	struct rsxWindow* win = rsx_find_window(ctx, surface->windowId, FALSE);
	struct rsxWindow wcopy = { 0 };
	if (win)
		wcopy = *win;
	LeaveCriticalSection(&ctx->win_lock);
	if (!win || !wcopy.visible)
		return FALSE;

	const UINT32 sw = MIN(surface->mappedWidth ? surface->mappedWidth : surface->width, surface->width);
	const UINT32 sh = MIN(surface->mappedHeight ? surface->mappedHeight : surface->height, surface->height);
	RECTANGLE_16 full = { 0, 0, (UINT16)MIN(sw, UINT16_MAX), (UINT16)MIN(sh, UINT16_MAX) };
	const RECTANGLE_16* rects = &full;
	UINT32 n = 1;
	if (!whole)
	{
		region16_intersect_rect(&surface->invalidRegion, &surface->invalidRegion, &full);
		rects = region16_rects(&surface->invalidRegion, &n);
		if (!rects || n == 0)
			return FALSE;
	}

	INT32 minx = INT32_MAX, miny = INT32_MAX, maxx = INT32_MIN, maxy = INT32_MIN;
	EnterCriticalSection(&ctx->fb_lock);
	for (UINT32 i = 0; i < n; i++)
	{
		INT32 sx = rects[i].left, sy = rects[i].top;
		INT32 dx = wcopy.x + sx, dy = wcopy.y + sy;
		INT32 cw = rects[i].right - rects[i].left, ch = rects[i].bottom - rects[i].top;
		if (dx < 0) { sx -= dx; cw += dx; dx = 0; }
		if (dy < 0) { sy -= dy; ch += dy; dy = 0; }
		if (dx + cw > (INT32)gdi->width) cw = (INT32)gdi->width - dx;
		if (dy + ch > (INT32)gdi->height) ch = (INT32)gdi->height - dy;
		if (cw <= 0 || ch <= 0)
			continue;
		freerdp_image_copy_no_overlap(gdi->primary_buffer, gdi->dstFormat, gdi->stride, (UINT32)dx, (UINT32)dy,
		                              (UINT32)cw, (UINT32)ch, surface->data, surface->format, surface->scanline,
		                              (UINT32)sx, (UINT32)sy, NULL, FREERDP_FLIP_NONE);
		minx = MIN(minx, dx);
		miny = MIN(miny, dy);
		maxx = MAX(maxx, dx + cw);
		maxy = MAX(maxy, dy + ch);
	}
	LeaveCriticalSection(&ctx->fb_lock);
	if (!whole)
		region16_clear(&surface->invalidRegion);
	if (minx >= maxx || miny >= maxy)
		return FALSE;
	out->left = (UINT16)minx;
	out->top = (UINT16)miny;
	out->right = (UINT16)maxx;
	out->bottom = (UINT16)maxy;
	return TRUE;
}

static UINT rsx_gfx_update_window(RdpgfxClientContext* gfx, gdiGfxSurface* surface)
{
	rdpGdi* gdi = (rdpGdi*)gfx->custom;
	rsxContext* ctx = ctx_of(gdi->context);
	RECTANGLE_16 r;
	if (rsx_blit_window_surface(ctx, surface, FALSE, &r) && ctx->cb.on_paint)
		ctx->cb.on_paint(ctx->user, r.left, r.top, r.right - r.left, r.bottom - r.top);
	return CHANNEL_RC_OK;
}

static UINT rsx_gfx_map_window(RdpgfxClientContext* gfx, UINT16 surfaceId, UINT64 windowId)
{
	rdpGdi* gdi = (rdpGdi*)gfx->custom;
	rsxContext* ctx = ctx_of(gdi->context);
	WLog_INFO(RSX_TAG, "GFX surface %" PRIu16 " -> window 0x%08" PRIx64, surfaceId, windowId);
	InterlockedExchange(&ctx->recompose_pending, 1);
	return CHANNEL_RC_OK;
}

static UINT rsx_gfx_unmap_window(RdpgfxClientContext* gfx, UINT64 windowId)
{
	rdpGdi* gdi = (rdpGdi*)gfx->custom;
	rsxContext* ctx = ctx_of(gdi->context);
	WLog_INFO(RSX_TAG, "GFX window 0x%08" PRIx64 " unmapped", windowId);
	InterlockedExchange(&ctx->recompose_pending, 1);
	return CHANNEL_RC_OK;
}

/* Vyčistí obraz a znova nakreslí všetky okná (po presune, skrytí alebo zatvorení okna). */
static void rsx_recompose(rsxContext* ctx)
{
	rdpGdi* gdi = ctx->common.context.gdi;
	RdpgfxClientContext* gfx = ctx->gfx;
	if (!gdi || !gfx || !gfx->GetSurfaceIds || !gfx->GetSurfaceData)
		return;
	UINT16* ids = NULL;
	UINT16 count = 0;
	EnterCriticalSection(&gfx->mux);
	if (gfx->GetSurfaceIds(gfx, &ids, &count) == CHANNEL_RC_OK)
	{
		BOOL any_window = FALSE;
		for (UINT16 i = 0; i < count; i++)
		{
			gdiGfxSurface* sf = (gdiGfxSurface*)gfx->GetSurfaceData(gfx, ids[i]);
			if (sf && sf->windowMapped)
				any_window = TRUE;
		}
		if (any_window)
		{
			EnterCriticalSection(&ctx->fb_lock);
			memset(gdi->primary_buffer, 0, (size_t)gdi->stride * gdi->height);
			LeaveCriticalSection(&ctx->fb_lock);
			for (UINT16 i = 0; i < count; i++)
			{
				gdiGfxSurface* sf = (gdiGfxSurface*)gfx->GetSurfaceData(gfx, ids[i]);
				RECTANGLE_16 r;
				if (sf && sf->windowMapped)
					rsx_blit_window_surface(ctx, sf, TRUE, &r);
			}
		}
		if (any_window && ctx->cb.on_paint)
			ctx->cb.on_paint(ctx->user, 0, 0, (int32_t)gdi->width, (int32_t)gdi->height);
	}
	LeaveCriticalSection(&gfx->mux);
	free(ids);
}

static void rsx_log_window(const char* what, const WINDOW_ORDER_INFO* oi, const WINDOW_STATE_ORDER* ws)
{
	if (!ws)
	{
		WLog_INFO(RSX_TAG, "RAIL window %s id=0x%08" PRIx32, what, oi->windowId);
		return;
	}
	WLog_INFO(RSX_TAG,
	          "RAIL window %s id=0x%08" PRIx32 " fields=0x%08" PRIx32 " owner=0x%08" PRIx32 " show=%" PRIu32
	          " pos=%" PRId32 ",%" PRId32 " size=%" PRIu32 "x%" PRIu32 " style=0x%08" PRIx32,
	          what, oi->windowId, oi->fieldFlags, ws->ownerWindowId, ws->showState, ws->windowOffsetX,
	          ws->windowOffsetY, ws->windowWidth, ws->windowHeight, ws->style);
}

static void rsx_emit_window(rsxContext* ctx, int32_t op, const struct rsxWindow* w)
{
	if (!ctx->cb.on_window)
		return;
	ctx->cb.on_window(ctx->user, op, (uint32_t)w->id, w->owner, w->style, w->exstyle, (int32_t)w->show, w->x, w->y,
	                  (int32_t)w->w, (int32_t)w->h, w->title);
}

static void rsx_window_changed(rdpContext* context, const WINDOW_ORDER_INFO* oi, const WINDOW_STATE_ORDER* ws)
{
	rsxContext* ctx = ctx_of(context);
	UINT32 f = oi->fieldFlags;
	struct rsxWindow copy = { 0 };
	BOOL have = FALSE;
	EnterCriticalSection(&ctx->win_lock);
	struct rsxWindow* w = rsx_find_window(ctx, oi->windowId, TRUE);
	if (w)
	{
		if (f & WINDOW_ORDER_FIELD_OWNER)
			w->owner = ws->ownerWindowId;
		if (f & WINDOW_ORDER_FIELD_STYLE)
		{
			w->style = ws->style;
			w->exstyle = ws->extendedStyle;
		}
		if (f & WINDOW_ORDER_FIELD_TITLE)
		{
			w->title[0] = '\0';
			if (ws->titleInfo.string && ws->titleInfo.length >= 2)
				(void)ConvertWCharNToUtf8((const WCHAR*)ws->titleInfo.string, ws->titleInfo.length / sizeof(WCHAR),
				                          w->title, sizeof(w->title) - 1);
			w->title[sizeof(w->title) - 1] = '\0';
		}
		if (f & WINDOW_ORDER_FIELD_WND_OFFSET)
		{
			w->x = ws->windowOffsetX;
			w->y = ws->windowOffsetY;
		}
		if (f & WINDOW_ORDER_FIELD_WND_SIZE)
		{
			w->w = ws->windowWidth;
			w->h = ws->windowHeight;
		}
		if (f & WINDOW_ORDER_FIELD_SHOW)
		{
			w->show = ws->showState;
			w->visible = (ws->showState != 0 && ws->showState != 2); /* SW_HIDE, SW_SHOWMINIMIZED */
		}
		copy = *w;
		have = TRUE;
	}
	LeaveCriticalSection(&ctx->win_lock);
	/* ku ktorej aplikácii okno patrí (viac aplikácií v jednom spojení – každá karta ukazuje len svoje okná) */
	if (have && (f & WINDOW_ORDER_STATE_NEW) && copy.owner == 0 && ctx->rail && ctx->rail->ClientGetAppIdRequest)
	{
		RAIL_GET_APPID_REQ_ORDER req = { 0 };
		req.windowId = (UINT32)copy.id;
		(void)ctx->rail->ClientGetAppIdRequest(ctx->rail, &req);
	}
	if (have && (f & (WINDOW_ORDER_FIELD_OWNER | WINDOW_ORDER_FIELD_STYLE | WINDOW_ORDER_FIELD_TITLE |
	                  WINDOW_ORDER_FIELD_SHOW | WINDOW_ORDER_FIELD_WND_OFFSET | WINDOW_ORDER_FIELD_WND_SIZE |
	                  WINDOW_ORDER_STATE_NEW)))
		rsx_emit_window(ctx, 0, &copy);
	if (f & (WINDOW_ORDER_FIELD_SHOW | WINDOW_ORDER_FIELD_WND_OFFSET | WINDOW_ORDER_FIELD_WND_SIZE |
	         WINDOW_ORDER_STATE_NEW))
	{
		InterlockedExchange(&ctx->recompose_pending, 1);
		rsx_schedule_refresh(ctx, 250);
	}
}

/* op 2: identifikácia aplikácie okna (title = "appId|názov procesu") */
static void rsx_emit_appid(rsxContext* ctx, UINT32 windowId, const WCHAR* appId, size_t appLen, const WCHAR* image,
                           size_t imageLen)
{
	if (!ctx->cb.on_window)
		return;
	char a[600] = { 0 }, i[600] = { 0 }, both[1201] = { 0 };
	if (appId)
		(void)ConvertWCharNToUtf8(appId, appLen, a, sizeof(a) - 1);
	if (image)
		(void)ConvertWCharNToUtf8(image, imageLen, i, sizeof(i) - 1);
	(void)_snprintf(both, sizeof(both) - 1, "%s|%s", a, i);
	WLog_INFO(RSX_TAG, "RAIL window 0x%08" PRIx32 " app id: %s", windowId, both);
	ctx->cb.on_window(ctx->user, 2, windowId, 0, 0, 0, 0, 0, 0, 0, 0, both);
}

static UINT rsx_rail_appid_response(RailClientContext* rail, const RAIL_GET_APPID_RESP_ORDER* r)
{
	rsxContext* ctx = (rsxContext*)rail->custom;
	rsx_emit_appid(ctx, r->windowId, r->applicationId, ARRAYSIZE(r->applicationId), NULL, 0);
	return CHANNEL_RC_OK;
}

static UINT rsx_rail_appid_response_ex(RailClientContext* rail, const RAIL_GET_APPID_RESP_EX* r)
{
	rsxContext* ctx = (rsxContext*)rail->custom;
	rsx_emit_appid(ctx, r->windowID, r->applicationID, ARRAYSIZE(r->applicationID), r->processImageName,
	               ARRAYSIZE(r->processImageName));
	return CHANNEL_RC_OK;
}

/* op 3: aktívne okno a poradie okien (title = "aktívne;id1,id2,…", prvé je navrchu) */
static BOOL rsx_monitored_desktop(rdpContext* context, const WINDOW_ORDER_INFO* oi, const MONITORED_DESKTOP_ORDER* md)
{
	rsxContext* ctx = ctx_of(context);
	if (!ctx->cb.on_window || !md)
		return TRUE;
	char buf[4096];
	int n = _snprintf(buf, sizeof(buf) - 1, "%s%" PRIu32 ";",
	                  (oi->fieldFlags & WINDOW_ORDER_FIELD_DESKTOP_ACTIVE_WND) ? "" : "-",
	                  (oi->fieldFlags & WINDOW_ORDER_FIELD_DESKTOP_ACTIVE_WND) ? md->activeWindowId : 0);
	if (n < 0)
		return TRUE;
	if ((oi->fieldFlags & WINDOW_ORDER_FIELD_DESKTOP_ZORDER) && md->windowIds)
	{
		for (UINT32 k = 0; k < md->numWindowIds && n < (int)sizeof(buf) - 16; k++)
		{
			int m = _snprintf(buf + n, sizeof(buf) - 1 - (size_t)n, k ? ",%" PRIu32 : "%" PRIu32, md->windowIds[k]);
			if (m < 0)
				break;
			n += m;
		}
	}
	else
	{
		/* bez poradia: zachová sa posledné známe */
		n += _snprintf(buf + n, sizeof(buf) - 1 - (size_t)n, "-");
	}
	buf[sizeof(buf) - 1] = '\0';
	ctx->cb.on_window(ctx->user, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, buf);
	return TRUE;
}

static BOOL rsx_altsec_order_info(rdpContext* context, UINT8 orderType, const char* orderName)
{
	static volatile LONG n = 0;
	WINPR_UNUSED(context);
	if (InterlockedIncrement(&n) <= 40)
		WLog_INFO(RSX_TAG, "altsec order %" PRIu8 " %s", orderType, orderName ? orderName : "?");
	return TRUE;
}

/* Diagnostika: aké druhy grafických aktualizácií server posiela (prvé výskyty a súčty). */

/* ---------------- Posun obsahu (ScrBlt) ----------------
 * Pri posúvaní zoznamu server pošle ScrBlt (kopírovanie časti obrazovky). Namiesto opätovného odoslania celej
 * prekreslenej oblasti ho prehliadaču pošleme ako príkaz „kopíruj“ a dokreslí sa len nový pás. */
#ifndef MIN
#define MIN(a, b) ((a) < (b) ? (a) : (b))
#endif
#ifndef MAX
#define MAX(a, b) ((a) > (b) ? (a) : (b))
#endif
static pScrBlt rsx_orig_scrblt;

static BOOL rsx_scrblt(rdpContext* context, const SCRBLT_ORDER* o)
{
	rsxContext* ctx = ctx_of(context);
	rdpGdi* gdi = context->gdi;
	if (!rsx_orig_scrblt)
		return FALSE;
	if (!ctx->cb.on_copy || !ctx->paint_open || !gdi || gdi->drawing != gdi->primary || o->bRop != 0xCC)
		return rsx_orig_scrblt(context, o);

	INT32 x = o->nLeftRect, y = o->nTopRect, w = o->nWidth, h = o->nHeight;
	INT32 sx = o->nXSrc, sy = o->nYSrc;
	/* orezanie podľa hraníc príkazu (clip) a plochy – rovnako ako pri samotnom kreslení */
	HGDI_RGN clip = gdi->drawing->hdc->clip;
	INT32 cl = 0, ct = 0, cr = (INT32)gdi->width, cb = (INT32)gdi->height;
	if (clip && !clip->null)
	{
		cl = MAX(cl, clip->x);
		ct = MAX(ct, clip->y);
		cr = MIN(cr, clip->x + clip->w);
		cb = MIN(cb, clip->y + clip->h);
	}
	if (x < cl) { sx += cl - x; w -= cl - x; x = cl; }
	if (y < ct) { sy += ct - y; h -= ct - y; y = ct; }
	if (x + w > cr) w = cr - x;
	if (y + h > cb) h = cb - y;
	/* zdroj musí byť celý na ploche */
	if (sx < 0) { x -= sx; w += sx; sx = 0; }
	if (sy < 0) { y -= sy; h += sy; sy = 0; }
	if (sx + w > (INT32)gdi->width) w = (INT32)gdi->width - sx;
	if (sy + h > (INT32)gdi->height) h = (INT32)gdi->height - sy;
	if (w <= 0 || h <= 0)
		return rsx_orig_scrblt(context, o);

	/* doterajšie kreslenie v tomto snímku nahlásime pred kopírovaním (poradie musí sedieť) */
	HGDI_RGN inv = gdi->primary->hdc->hwnd->invalid;
	if (!inv->null && inv->w > 0 && inv->h > 0 && ctx->cb.on_paint)
		ctx->cb.on_paint(ctx->user, inv->x, inv->y, inv->w, inv->h);
	inv->null = TRUE;
	gdi->primary->hdc->hwnd->ninvalid = 0;

	const BOOL ok = rsx_orig_scrblt(context, o);

	/* cieľ kopírovania nehlásime ako zmenu – prehliadač ho skopíruje sám */
	inv->null = TRUE;
	gdi->primary->hdc->hwnd->ninvalid = 0;
	if (ok)
		ctx->cb.on_copy(ctx->user, sx, sy, w, h, x, y);
	return ok;
}

static pBitmapUpdate rsx_orig_bitmap;
static pSurfaceBits rsx_orig_surface_bits;
static volatile LONG rsx_n_bitmap, rsx_n_surface, rsx_n_primary;

static BOOL rsx_diag_bitmap(rdpContext* context, const BITMAP_UPDATE* b)
{
	LONG n = InterlockedIncrement(&rsx_n_bitmap);
	if (n <= 3 || (n % 200) == 0)
		WLog_INFO(RSX_TAG, "diag: bitmap update #%d (%" PRIu32 " rects)", (int)n, b->number);
	return rsx_orig_bitmap ? rsx_orig_bitmap(context, b) : TRUE;
}

static BOOL rsx_diag_surface_bits(rdpContext* context, const SURFACE_BITS_COMMAND* c)
{
	LONG n = InterlockedIncrement(&rsx_n_surface);
	if (n <= 3 || (n % 200) == 0)
		WLog_INFO(RSX_TAG, "diag: surface bits #%d codec %" PRIu32, (int)n, c->bmp.codecID);
	return rsx_orig_surface_bits ? rsx_orig_surface_bits(context, c) : TRUE;
}

static BOOL rsx_diag_primary(rdpContext* context, const ORDER_INFO* oi, const char* name)
{
	WINPR_UNUSED(context);
	WINPR_UNUSED(oi);
	LONG n = InterlockedIncrement(&rsx_n_primary);
	if (n <= 5 || (n % 500) == 0)
		WLog_INFO(RSX_TAG, "diag: primary order #%d %s", (int)n, name ? name : "?");
	return TRUE;
}

static BOOL rsx_window_create(rdpContext* context, const WINDOW_ORDER_INFO* oi, const WINDOW_STATE_ORDER* ws)
{
	rsx_log_window("create", oi, ws);
	rsx_window_changed(context, oi, ws);
	return TRUE;
}

static BOOL rsx_window_update(rdpContext* context, const WINDOW_ORDER_INFO* oi, const WINDOW_STATE_ORDER* ws)
{
	if (oi->fieldFlags & (WINDOW_ORDER_FIELD_SHOW | WINDOW_ORDER_FIELD_WND_OFFSET | WINDOW_ORDER_FIELD_WND_SIZE))
		rsx_log_window("update", oi, ws);
	rsx_window_changed(context, oi, ws);
	return TRUE;
}

static BOOL rsx_window_delete(rdpContext* context, const WINDOW_ORDER_INFO* oi)
{
	rsxContext* ctx = ctx_of(context);
	rsx_log_window("delete", oi, NULL);
	EnterCriticalSection(&ctx->win_lock);
	struct rsxWindow* w = rsx_find_window(ctx, oi->windowId, FALSE);
	struct rsxWindow copy = { 0 };
	BOOL have = FALSE;
	if (w)
	{
		copy = *w;
		have = TRUE;
		w->used = FALSE;
	}
	LeaveCriticalSection(&ctx->win_lock);
	if (have)
		rsx_emit_window(ctx, 1, &copy);
	InterlockedExchange(&ctx->recompose_pending, 1);
	rsx_schedule_refresh(ctx, 250);
	return TRUE;
}

/* ---------------- Schránka (text) ---------------- */

static UINT rsx_clip_send_format_list(rsxContext* ctx)
{
	CliprdrClientContext* c = ctx->cliprdr;
	CLIPRDR_FORMAT fmt = { 0 };
	CLIPRDR_FORMAT_LIST list = { 0 };
	if (!c)
		return CHANNEL_RC_OK;
	fmt.formatId = CF_UNICODETEXT_ID;
	fmt.formatName = NULL;
	list.common.msgType = CB_FORMAT_LIST;
	EnterCriticalSection(&ctx->clip_lock);
	list.numFormats = ctx->local_clip ? 1 : 0;
	LeaveCriticalSection(&ctx->clip_lock);
	list.formats = &fmt;
	return c->ClientFormatList(c, &list);
}

static UINT rsx_clip_monitor_ready(CliprdrClientContext* c, const CLIPRDR_MONITOR_READY* m)
{
	rsxContext* ctx = (rsxContext*)c->custom;
	CLIPRDR_CAPABILITIES caps = { 0 };
	CLIPRDR_GENERAL_CAPABILITY_SET general = { 0 };
	WINPR_UNUSED(m);
	general.capabilitySetType = CB_CAPSTYPE_GENERAL;
	general.capabilitySetLength = 12;
	general.version = CB_CAPS_VERSION_2;
	general.generalFlags = CB_USE_LONG_FORMAT_NAMES;
	caps.cCapabilitiesSets = 1;
	caps.capabilitySets = (CLIPRDR_CAPABILITY_SET*)&general;
	UINT rc = c->ClientCapabilities(c, &caps);
	if (rc != CHANNEL_RC_OK)
		return rc;
	return rsx_clip_send_format_list(ctx);
}

static UINT rsx_clip_server_caps(CliprdrClientContext* c, const CLIPRDR_CAPABILITIES* caps)
{
	WINPR_UNUSED(c);
	WINPR_UNUSED(caps);
	return CHANNEL_RC_OK;
}

static UINT rsx_clip_server_format_list(CliprdrClientContext* c, const CLIPRDR_FORMAT_LIST* list)
{
	CLIPRDR_FORMAT_LIST_RESPONSE resp = { 0 };
	BOOL hasText = FALSE;
	resp.common.msgType = CB_FORMAT_LIST_RESPONSE;
	resp.common.msgFlags = CB_RESPONSE_OK;
	UINT rc = c->ClientFormatListResponse(c, &resp);
	for (UINT32 i = 0; i < list->numFormats; i++)
		if (list->formats[i].formatId == CF_UNICODETEXT_ID)
			hasText = TRUE;
	if (rc == CHANNEL_RC_OK && hasText)
	{
		CLIPRDR_FORMAT_DATA_REQUEST req = { 0 };
		req.common.msgType = CB_FORMAT_DATA_REQUEST;
		req.requestedFormatId = CF_UNICODETEXT_ID;
		rc = c->ClientFormatDataRequest(c, &req);
	}
	return rc;
}

static UINT rsx_clip_server_format_list_response(CliprdrClientContext* c, const CLIPRDR_FORMAT_LIST_RESPONSE* r)
{
	WINPR_UNUSED(c);
	WINPR_UNUSED(r);
	return CHANNEL_RC_OK;
}

static UINT rsx_clip_server_data_response(CliprdrClientContext* c, const CLIPRDR_FORMAT_DATA_RESPONSE* r)
{
	rsxContext* ctx = (rsxContext*)c->custom;
	if ((r->common.msgFlags & CB_RESPONSE_OK) && r->requestedFormatData && r->common.dataLen >= 2 && ctx->cb.on_clipboard)
	{
		size_t len = 0;
		char* utf8 = ConvertWCharNToUtf8Alloc((const WCHAR*)r->requestedFormatData, r->common.dataLen / 2, &len);
		if (utf8)
		{
			ctx->cb.on_clipboard(ctx->user, utf8);
			free(utf8);
		}
	}
	return CHANNEL_RC_OK;
}

static UINT rsx_clip_server_data_request(CliprdrClientContext* c, const CLIPRDR_FORMAT_DATA_REQUEST* req)
{
	rsxContext* ctx = (rsxContext*)c->custom;
	CLIPRDR_FORMAT_DATA_RESPONSE resp = { 0 };
	WCHAR* wide = NULL;
	size_t wlen = 0;
	resp.common.msgType = CB_FORMAT_DATA_RESPONSE;
	EnterCriticalSection(&ctx->clip_lock);
	if (req->requestedFormatId == CF_UNICODETEXT_ID && ctx->local_clip)
		wide = ConvertUtf8ToWCharAlloc(ctx->local_clip, &wlen);
	LeaveCriticalSection(&ctx->clip_lock);
	if (wide)
	{
		resp.common.msgFlags = CB_RESPONSE_OK;
		resp.common.dataLen = (UINT32)((wlen + 1) * sizeof(WCHAR));
		resp.requestedFormatData = (const BYTE*)wide;
	}
	else
		resp.common.msgFlags = CB_RESPONSE_FAIL;
	UINT rc = c->ClientFormatDataResponse(c, &resp);
	free(wide);
	return rc;
}

/* ---------------- Kanály ---------------- */

static void rsx_on_channel_connected(void* context, const ChannelConnectedEventArgs* e)
{
	rsxContext* ctx = (rsxContext*)context;
	WLog_INFO(RSX_TAG, "channel connected: %s", e->name);
	if (strcmp(e->name, RAIL_SVC_CHANNEL_NAME) == 0)
	{
		RailClientContext* rail = (RailClientContext*)e->pInterface;
		ctx->rail = rail;
		rail->custom = ctx;
		rail->ServerHandshake = rsx_rail_server_handshake;
		rail->ServerHandshakeEx = rsx_rail_server_handshake_ex;
		rail->ServerExecuteResult = rsx_rail_exec_result;
		rail->ServerGetAppIdResponse = rsx_rail_appid_response;
		rail->ServerGetAppidResponseExtended = rsx_rail_appid_response_ex;
	}
	else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
	{
		CliprdrClientContext* c = (CliprdrClientContext*)e->pInterface;
		ctx->cliprdr = c;
		c->custom = ctx;
		c->MonitorReady = rsx_clip_monitor_ready;
		c->ServerCapabilities = rsx_clip_server_caps;
		c->ServerFormatList = rsx_clip_server_format_list;
		c->ServerFormatListResponse = rsx_clip_server_format_list_response;
		c->ServerFormatDataResponse = rsx_clip_server_data_response;
		c->ServerFormatDataRequest = rsx_clip_server_data_request;
	}
	else if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
	{
		ctx->disp = (DispClientContext*)e->pInterface;
	}
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
	{
		RdpgfxClientContext* gfx = (RdpgfxClientContext*)e->pInterface;
		if (gdi_graphics_pipeline_init(ctx->common.context.gdi, gfx))
		{
			gfx->UpdateWindowFromSurface = rsx_gfx_update_window;
			gfx->MapWindowForSurface = rsx_gfx_map_window;
			gfx->UnmapWindowForSurface = rsx_gfx_unmap_window;
			ctx->gfx = gfx;
		}
		else
			WLog_ERR(RSX_TAG, "gdi_graphics_pipeline_init failed");
	}
	else
	{
		freerdp_client_OnChannelConnectedEventHandler(context, e);
	}
}

static void rsx_on_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e)
{
	rsxContext* ctx = (rsxContext*)context;
	if (strcmp(e->name, RAIL_SVC_CHANNEL_NAME) == 0)
		ctx->rail = NULL;
	else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
		ctx->cliprdr = NULL;
	else if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
		ctx->disp = NULL;
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
	{
		ctx->gfx = NULL;
		gdi_graphics_pipeline_uninit(ctx->common.context.gdi, (RdpgfxClientContext*)e->pInterface);
	}
	else
		freerdp_client_OnChannelDisconnectedEventHandler(context, e);
}

/* ---------------- Vyjednanie schopností (Confirm Active) ----------------
 * FreeRDP pri čítaní Demand Active zníži zoznam kreslených príkazov klienta na prienik so serverom.
 * Nové Windows Servery (2022/2025) neohlasujú žiadne primárne príkazy, takže klient potom v Confirm Active
 * ohlási prázdnu podporu – a server mu prestane posielať aj okenné príkazy RemoteApp (mstsc ich dostáva,
 * lebo ohlasuje vlastnú podporu). Preto do odchádzajúceho Confirm Active vrátime pôvodný zoznam klienta. */

static rdpTransportIo rsx_orig_io;

static void rsx_hex(char* out, size_t outlen, const BYTE* p, size_t n)
{
	size_t o = 0;
	for (size_t i = 0; i < n && o + 3 < outlen; i++)
		o += (size_t)sprintf_s(out + o, outlen - o, "%02x", p[i]);
	out[o] = 0;
}

/* Nájde začiatok zoznamu capability setov v Demand/Confirm Active (slow-path, bez RDP šifrovania). */
static BYTE* rsx_find_caps(BYTE* b, size_t n, BOOL outgoing, UINT16* pduType, BYTE** end)
{
	if (n < 20 || b[0] != 3 || b[5] != 0xF0)
		return NULL;
	size_t o = 7;
	const BYTE mcs = (BYTE)(b[o] >> 2);
	if (mcs != (outgoing ? 25 : 26)) /* SendDataRequest / SendDataIndication */
		return NULL;
	o += 1 + 2 + 2 + 1; /* type, initiator, channelId, flags */
	if (o >= n)
		return NULL;
	o += (b[o] & 0x80) ? 2 : 1; /* PER length */
	if (o + 6 > n)
		return NULL;
	const UINT16 type = (UINT16)(b[o + 2] | (b[o + 3] << 8));
	*pduType = (UINT16)(type & 0x0F);
	if (*pduType != (outgoing ? 3 : 1)) /* CONFIRMACTIVE / DEMANDACTIVE */
		return NULL;
	o += 6 + 4; /* share control header, shareId */
	if (outgoing)
		o += 2; /* originatorId */
	if (o + 4 > n)
		return NULL;
	const UINT16 lenSrc = (UINT16)(b[o] | (b[o + 1] << 8));
	const UINT16 lenCaps = (UINT16)(b[o + 2] | (b[o + 3] << 8));
	o += 4 + lenSrc;
	if (o + lenCaps > n || lenCaps < 4)
		return NULL;
	*end = b + o + lenCaps;
	return b + o + 4; /* numberCapabilities + pad */
}

static void rsx_inspect_caps(rsxContext* ctx, BYTE* b, size_t n, BOOL outgoing)
{
	UINT16 pduType = 0;
	BYTE* end = NULL;
	BYTE* c = rsx_find_caps(b, n, outgoing, &pduType, &end);
	if (!c)
		return;
	const char* dir = outgoing ? "confirm active" : "demand active";
	if (outgoing)
	{
		char full[4200];
		rsx_hex(full, sizeof(full), c - 4, (size_t)(end - (c - 4)) > 2000 ? 2000 : (size_t)(end - (c - 4)));
		const size_t total = strlen(full);
		for (size_t off = 0; off < total; off += 300)
		{
			char part[301];
			strncpy_s(part, sizeof(part), full + off, 300);
			WLog_INFO(RSX_TAG, "confirm active caps hex [%03" PRIuz "]: %s", off / 2, part);
		}
	}
	while (c + 4 <= end)
	{
		const UINT16 type = (UINT16)(c[0] | (c[1] << 8));
		const UINT16 len = (UINT16)(c[2] | (c[3] << 8));
		if (len < 4 || c + len > end)
			break;
		char hex[200];
		if (type == 0x0003 && len >= 68) /* CAPSTYPE_ORDER: orderSupport na offsete 36 */
		{
			BYTE* sup = c + 36;
			rsx_hex(hex, sizeof(hex), sup, 32);
			WLog_INFO(RSX_TAG, "%s: order support %s (orderFlags 0x%04x)", dir, hex, (unsigned)(c[34] | (c[35] << 8)));
			if (outgoing && ctx->order_patch)
			{
				BOOL empty = TRUE;
				for (int i = 0; i < 32; i++)
					if (sup[i])
						empty = FALSE;
				if (empty)
				{
					memcpy(sup, ctx->order_support_default, 32);
					BYTE* os = (BYTE*)freerdp_settings_get_pointer_writable(ctx->common.context.settings, FreeRDP_OrderSupport);
					if (os)
						memcpy(os, ctx->order_support_default, 32);
					rsx_hex(hex, sizeof(hex), sup, 32);
					WLog_INFO(RSX_TAG, "confirm active: order support restored to client defaults %s", hex);
				}
			}
		}
		else if (type == 0x0018 || type == 0x0017) /* CAPSTYPE_WINDOW, CAPSTYPE_RAIL */
		{
			rsx_hex(hex, sizeof(hex), c + 4, (size_t)(len - 4));
			WLog_INFO(RSX_TAG, "%s: %s caps %s", dir, type == 0x0018 ? "window list" : "remote programs", hex);
		}
		c += len;
	}
}

static int rsx_write_pdu(rdpTransport* transport, wStream* s)
{
	rdpContext* context = transport_get_context(transport);
	if (context)
		rsx_inspect_caps(ctx_of(context), Stream_Buffer(s), Stream_GetPosition(s), TRUE);
	return rsx_orig_io.WritePdu(transport, s);
}

/* Diagnostika: počty fast-path aktualizácií podľa typu (0 = kreslené/okenné príkazy, 1 = bitmapy, ...). */
static volatile LONG rsx_fp_count[16];
static UINT64 rsx_fp_logged_at;

static void rsx_count_fastpath(const BYTE* b, size_t n)
{
	if (n < 3 || (b[0] & 0x03) != 0 || (b[0] & 0xC0) != 0)
		return; /* nie fast-path alebo šifrované RDP šifrovaním */
	size_t o = 1;
	size_t len = b[o++];
	if (len & 0x80)
	{
		if (o >= n)
			return;
		len = ((len & 0x7F) << 8) | b[o++];
	}
	if (len > n)
		len = n;
	while (o + 3 <= len)
	{
		const BYTE h = b[o++];
		if (((h >> 6) & 0x03) == 2)
			o++; /* compressionFlags */
		if (o + 2 > len)
			break;
		const UINT16 size = (UINT16)(b[o] | (b[o + 1] << 8));
		o += 2;
		const LONG cnt = InterlockedIncrement(&rsx_fp_count[h & 0x0F]);
		if ((h & 0x0F) == 0 && cnt <= 40 && o <= len)
		{
			char hex[200];
			const size_t avail = len - o;
			rsx_hex(hex, sizeof(hex), b + o, (size > avail ? avail : size) > 64 ? 64 : (size > avail ? avail : size));
			WLog_INFO(RSX_TAG, "diag: fastpath orders #%ld hdr 0x%02x size %u: %s", cnt, h, size, hex);
		}
		o += size;
	}
	const UINT64 now = GetTickCount64();
	if (now - rsx_fp_logged_at > 10000)
	{
		rsx_fp_logged_at = now;
		WLog_INFO(RSX_TAG, "diag: fastpath updates orders=%ld bitmap=%ld palette=%ld sync=%ld surfcmds=%ld ptr=%ld other=%ld",
		          rsx_fp_count[0], rsx_fp_count[1], rsx_fp_count[2], rsx_fp_count[3], rsx_fp_count[4],
		          rsx_fp_count[5] + rsx_fp_count[6] + rsx_fp_count[7] + rsx_fp_count[8] + rsx_fp_count[9] +
		              rsx_fp_count[10] + rsx_fp_count[11],
		          rsx_fp_count[12] + rsx_fp_count[13] + rsx_fp_count[14] + rsx_fp_count[15]);
	}
}

static int rsx_read_pdu(rdpTransport* transport, wStream* s)
{
	const int rc = rsx_orig_io.ReadPdu(transport, s);
	rdpContext* context = transport_get_context(transport);
	if (rc > 0 && context)
	{
		size_t n = Stream_GetPosition(s);
		if (n < 8)
			n = Stream_Length(s);
		if (Stream_Buffer(s)[0] == 3)
		{
			rsx_inspect_caps(ctx_of(context), Stream_Buffer(s), n, FALSE);
			/* slow-path dáta: typ share data PDU (2 = update) */
			static volatile LONG slow;
			if (InterlockedIncrement(&slow) % 200 == 1)
				WLog_INFO(RSX_TAG, "diag: slow-path pdu #%ld len %" PRIuz, slow, n);
		}
		else
			rsx_count_fastpath(Stream_Buffer(s), n);
	}
	return rc;
}

/* ---------------- Ďalšie statické kanály RemoteApp (rail_wi, rail_ri) ----------------
 * mstsc pri RemoteApp otvára okrem „rail“ aj kanály „rail_wi“ a „rail_ri“. Zatiaľ ich len otvoríme
 * a zaznamenáme, čo na nich server posiela (diagnostika okenných informácií). */

typedef struct
{
	CHANNEL_DEF def;
	CHANNEL_ENTRY_POINTS_FREERDP_EX ep;
	LPVOID init_handle;
	DWORD open_handle;
	volatile LONG received;
} rsxSpyChannel;

static VOID VCAPITYPE rsx_spy_open_event(LPVOID user, DWORD openHandle, UINT event, LPVOID pData, UINT32 dataLength,
                                         UINT32 totalLength, UINT32 dataFlags)
{
	rsxSpyChannel* ch = (rsxSpyChannel*)user;
	WINPR_UNUSED(openHandle);
	if (event != CHANNEL_EVENT_DATA_RECEIVED || !ch)
		return;
	const LONG n = InterlockedIncrement(&ch->received);
	if (n <= 30 || (n % 100) == 0)
	{
		char hex[420];
		rsx_hex(hex, sizeof(hex), (const BYTE*)pData, dataLength > 200 ? 200 : dataLength);
		WLog_INFO(RSX_TAG, "channel %s data #%ld len %" PRIu32 "/%" PRIu32 " flags 0x%08" PRIx32 ": %s", ch->def.name,
		          n, dataLength, totalLength, dataFlags, hex);
	}
}

static VOID VCAPITYPE rsx_spy_init_event(LPVOID user, LPVOID pInitHandle, UINT event, LPVOID pData, UINT dataLength)
{
	rsxSpyChannel* ch = (rsxSpyChannel*)user;
	WINPR_UNUSED(pData);
	WINPR_UNUSED(dataLength);
	if (!ch)
		return;
	WLog_INFO(RSX_TAG, "channel %s init event %" PRIu32, ch->def.name, event);
	if (event == CHANNEL_EVENT_CONNECTED)
	{
		const UINT rc = ch->ep.pVirtualChannelOpenEx(pInitHandle, &ch->open_handle, ch->def.name, rsx_spy_open_event);
		WLog_INFO(RSX_TAG, "channel %s open -> %" PRIu32, ch->def.name, rc);
	}
}

static BOOL VCAPITYPE rsx_spy_entry(PCHANNEL_ENTRY_POINTS_EX pEntryPoints, PVOID pInitHandle)
{
	PCHANNEL_ENTRY_POINTS_FREERDP_EX ep = (PCHANNEL_ENTRY_POINTS_FREERDP_EX)pEntryPoints;
	rsxSpyChannel* ch = (rsxSpyChannel*)ep->pExtendedData;
	if (!ch)
		return FALSE;
	ch->ep = *ep;
	ch->init_handle = pInitHandle;
	const UINT rc = ch->ep.pVirtualChannelInitEx(ch, NULL, pInitHandle, &ch->def, 1, VIRTUAL_CHANNEL_VERSION_WIN2000,
	                                             rsx_spy_init_event);
	return rc == CHANNEL_RC_OK;
}

/* FreeRDP odmietne druhý kanál s tou istou vstupnou funkciou, preto má každý kanál vlastnú. */
static BOOL VCAPITYPE rsx_spy_entry2(PCHANNEL_ENTRY_POINTS_EX pEntryPoints, PVOID pInitHandle)
{
	return rsx_spy_entry(pEntryPoints, pInitHandle);
}

/* Pozn.: štruktúra kanála žije do konca procesu (malá diagnostická alokácia na spojenie). */
static void rsx_load_spy_channel(rdpContext* context, const char* name, BOOL second)
{
	rsxSpyChannel* ch = (rsxSpyChannel*)calloc(1, sizeof(rsxSpyChannel));
	if (!ch)
		return;
	strncpy_s(ch->def.name, sizeof(ch->def.name), name, _TRUNCATE);
	ch->def.options = CHANNEL_OPTION_INITIALIZED | CHANNEL_OPTION_ENCRYPT_RDP | CHANNEL_OPTION_COMPRESS_RDP |
	                  CHANNEL_OPTION_SHOW_PROTOCOL;
	const int rc = freerdp_channels_client_load_ex(context->channels, context->settings,
	                                              second ? rsx_spy_entry2 : rsx_spy_entry, ch);
	WLog_INFO(RSX_TAG, "channel %s load -> %d", name, rc);
}

/* ---------------- Životný cyklus ---------------- */

static BOOL rsx_pre_connect(freerdp* instance)
{
	rdpContext* context = instance->context;
	PubSub_SubscribeChannelConnected(context->pubSub, rsx_on_channel_connected);
	PubSub_SubscribeChannelDisconnected(context->pubSub, rsx_on_channel_disconnected);
	return TRUE;
}

/* freerdp_connect po PreConnect volá utils_reload_channels, ktorý kanály zahodí a načíta
 * znova cez instance->LoadChannels – extra kanály preto pridávame až tu. */
static BOOL rsx_load_channels(freerdp* instance)
{
	if (!freerdp_client_load_channels(instance))
		return FALSE;
	rdpContext* context = instance->context;
	if (freerdp_settings_get_bool(context->settings, FreeRDP_RemoteApplicationMode))
	{
		const char* spy = getenv("RSX_RAIL_EXTRA_CHANNELS");
		if (!(spy && strcmp(spy, "0") == 0))
		{
			rsx_load_spy_channel(context, "rail_wi", FALSE);
			rsx_load_spy_channel(context, "rail_ri", TRUE);
		}
	}
	return TRUE;
}

static BOOL rsx_post_connect(freerdp* instance)
{
	rdpContext* context = instance->context;
	rsxContext* ctx = ctx_of(context);
	rdpPointer pointer = { 0 };

	if (!gdi_init(instance, PIXEL_FORMAT_BGRX32))
		return FALSE;

	pointer.size = sizeof(rsxPointer);
	pointer.New = rsx_pointer_new;
	pointer.Free = rsx_pointer_free;
	pointer.Set = rsx_pointer_set;
	pointer.SetNull = rsx_pointer_set_null;
	pointer.SetDefault = rsx_pointer_set_default;
	pointer.SetPosition = rsx_pointer_set_position;
	graphics_register_pointer(context->graphics, &pointer);

	context->update->BeginPaint = rsx_begin_paint;
	context->update->EndPaint = rsx_end_paint;
	context->update->DesktopResize = rsx_desktop_resize;
	if (context->update->window)
	{
		context->update->window->WindowCreate = rsx_window_create;
		context->update->window->WindowUpdate = rsx_window_update;
		context->update->window->WindowDelete = rsx_window_delete;
		context->update->window->MonitoredDesktop = rsx_monitored_desktop;
	}
	if (context->update->altsec)
		context->update->altsec->DrawOrderInfo = rsx_altsec_order_info;
	rsx_orig_bitmap = context->update->BitmapUpdate;
	context->update->BitmapUpdate = rsx_diag_bitmap;
	rsx_orig_surface_bits = context->update->SurfaceBits;
	context->update->SurfaceBits = rsx_diag_surface_bits;
	if (context->update->primary)
		context->update->primary->OrderInfo = rsx_diag_primary;
	if (context->update->primary && getenv("RSX_NO_SCRBLT_COPY") == NULL)
	{
		rsx_orig_scrblt = context->update->primary->ScrBlt;
		context->update->primary->ScrBlt = rsx_scrblt;
	}

	{
		const UINT32 cnt = freerdp_settings_get_uint32(context->settings, FreeRDP_ChannelCount);
		for (UINT32 i = 0; i < cnt; i++)
		{
			const CHANNEL_DEF* d =
			    (const CHANNEL_DEF*)freerdp_settings_get_pointer_array(context->settings, FreeRDP_ChannelDefArray, i);
			if (d)
				WLog_INFO(RSX_TAG, "static channel %" PRIu32 ": %s options 0x%08" PRIx32, i, d->name, d->options);
		}
	}
	ctx->connected = TRUE;
	if (ctx->cb.on_resize)
		ctx->cb.on_resize(ctx->user, (int32_t)context->gdi->width, (int32_t)context->gdi->height);
	if (ctx->cb.on_state)
		ctx->cb.on_state(ctx->user, 1, 0, "connected");
	return TRUE;
}

static void rsx_post_disconnect(freerdp* instance)
{
	if (instance && instance->context)
	{
		rsxContext* ctx = ctx_of(instance->context);
		EnterCriticalSection(&ctx->fb_lock);
		gdi_free(instance);
		LeaveCriticalSection(&ctx->fb_lock);
	}
}

static DWORD rsx_verify_certificate(freerdp* instance, const char* host, UINT16 port, const char* common_name,
                                    const char* subject, const char* issuer, const char* fingerprint, DWORD flags)
{
	WINPR_UNUSED(instance);
	WINPR_UNUSED(host);
	WINPR_UNUSED(port);
	WINPR_UNUSED(common_name);
	WINPR_UNUSED(subject);
	WINPR_UNUSED(issuer);
	WINPR_UNUSED(fingerprint);
	WINPR_UNUSED(flags);
	/* Overenie certifikátu riadi nastavenie IgnoreCertificate; sem sa dostaneme len pri ignore_cert = 0. */
	return 0;
}

static DWORD rsx_verify_changed_certificate(freerdp* instance, const char* host, UINT16 port, const char* common_name,
                                            const char* subject, const char* issuer, const char* new_fingerprint,
                                            const char* old_subject, const char* old_issuer,
                                            const char* old_fingerprint, DWORD flags)
{
	WINPR_UNUSED(instance);
	WINPR_UNUSED(host);
	WINPR_UNUSED(port);
	WINPR_UNUSED(common_name);
	WINPR_UNUSED(subject);
	WINPR_UNUSED(issuer);
	WINPR_UNUSED(new_fingerprint);
	WINPR_UNUSED(old_subject);
	WINPR_UNUSED(old_issuer);
	WINPR_UNUSED(old_fingerprint);
	WINPR_UNUSED(flags);
	return 0;
}

static BOOL rsx_authenticate(freerdp* instance, char** username, char** password, char** domain, rdp_auth_reason reason)
{
	WINPR_UNUSED(instance);
	WINPR_UNUSED(reason);
	/* Údaje sú už v nastaveniach – nič sa nepýtame. */
	return (*username && *password);
}

static int rsx_logon_error_info(freerdp* instance, UINT32 data, UINT32 type)
{
	WINPR_UNUSED(instance);
	WINPR_UNUSED(data);
	WINPR_UNUSED(type);
	return 1;
}

/* ---------- Presmerovanie čipovej karty ----------
 * FreeRDP smartcard kanál volá WinSCard cez knižnicu z FreeRDP_WinSCardModule. Každé spojenie dostane vlastnú
 * kópiu rsxscard.dll (iná cesta = samostatný modul s vlastnými premennými), ktorú naviažeme na toto spojenie.
 * Volania potom idú cez on_scard do portálu a ďalej k agentovi na klientskom PC. */
typedef void(RSX_CALL* rsx_scard_bind_fn)(void* fn, void* user);

static int32_t RSX_CALL rsx_scard_transport(void* user, const uint8_t* req, uint32_t req_len, uint8_t* resp,
                                           uint32_t resp_cap, uint32_t* resp_len, uint32_t timeout_ms)
{
	rsxContext* ctx = (rsxContext*)user;
	if (!ctx || !ctx->cb.on_scard)
		return -1;
	return ctx->cb.on_scard(ctx->user, req, req_len, resp, resp_cap, resp_len, timeout_ms);
}

#ifdef _WIN32
static BOOL rsx_scard_dir(WCHAR* dir, size_t n, WCHAR* src, size_t srcn)
{
	HMODULE self = NULL;
	if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
	                        (LPCWSTR)(void*)&rsx_scard_transport, &self))
		return FALSE;
	WCHAR path[MAX_PATH] = { 0 };
	DWORD len = GetModuleFileNameW(self, path, MAX_PATH);
	if (len == 0 || len >= MAX_PATH)
		return FALSE;
	WCHAR* slash = wcsrchr(path, L'\\');
	if (!slash)
		return FALSE;
	slash[1] = 0;
	if (_snwprintf_s(src, srcn, _TRUNCATE, L"%lsrsxscard.dll", path) < 0)
		return FALSE;
	if (GetFileAttributesW(src) == INVALID_FILE_ATTRIBUTES)
		return FALSE;
	/* kópie najprv vedľa knižnice (Program Files – povolené aj pri AppLockeri), inak v TEMP */
	_snwprintf_s(dir, n, _TRUNCATE, L"%lsscard", path);
	if (CreateDirectoryW(dir, NULL) || GetLastError() == ERROR_ALREADY_EXISTS)
		return TRUE;
	WCHAR tmp[MAX_PATH] = { 0 };
	if (!GetTempPathW(MAX_PATH, tmp))
		return FALSE;
	_snwprintf_s(dir, n, _TRUNCATE, L"%lsRsxPortal-scard", tmp);
	return CreateDirectoryW(dir, NULL) || GetLastError() == ERROR_ALREADY_EXISTS;
}

/* zmaže staré kópie (tie, ktoré ešte niekto používa, sa zmazať nedajú – nevadí) */
static void rsx_scard_sweep(const WCHAR* dir)
{
	WCHAR pattern[MAX_PATH];
	_snwprintf_s(pattern, MAX_PATH, _TRUNCATE, L"%ls\\rsxscard-*.dll", dir);
	WIN32_FIND_DATAW fd;
	HANDLE f = FindFirstFileW(pattern, &fd);
	if (f == INVALID_HANDLE_VALUE)
		return;
	do
	{
		WCHAR p[MAX_PATH];
		_snwprintf_s(p, MAX_PATH, _TRUNCATE, L"%ls\\%ls", dir, fd.cFileName);
		DeleteFileW(p);
	} while (FindNextFileW(f, &fd));
	FindClose(f);
}

static BOOL rsx_scard_setup(rsxContext* ctx, rdpSettings* s)
{
	static volatile LONG counter = 0;
	WCHAR dir[MAX_PATH] = { 0 }, src[MAX_PATH] = { 0 };
	if (!rsx_scard_dir(dir, MAX_PATH, src, MAX_PATH))
	{
		WLog_ERR(RSX_TAG, "Smartcard: rsxscard.dll sa nenašla vedľa rsxrdp.dll");
		return FALSE;
	}
	rsx_scard_sweep(dir);
	_snwprintf_s(ctx->scard_path, MAX_PATH, _TRUNCATE, L"%ls\\rsxscard-%lu-%ld.dll", dir, GetCurrentProcessId(),
	             InterlockedIncrement(&counter));
	if (!CopyFileW(src, ctx->scard_path, FALSE))
	{
		WLog_ERR(RSX_TAG, "Smartcard: kópia rsxscard.dll zlyhala (%lu)", GetLastError());
		ctx->scard_path[0] = 0;
		return FALSE;
	}
	ctx->scard_module = LoadLibraryW(ctx->scard_path);
	rsx_scard_bind_fn bind =
	    ctx->scard_module ? (rsx_scard_bind_fn)(void*)GetProcAddress(ctx->scard_module, "rsxscard_bind") : NULL;
	if (!bind)
	{
		WLog_ERR(RSX_TAG, "Smartcard: rsxscard.dll sa nedá načítať (%lu)", GetLastError());
		return FALSE;
	}
	bind((void*)rsx_scard_transport, ctx);

	char utf8[MAX_PATH * 3] = { 0 };
	if (!WideCharToMultiByte(CP_UTF8, 0, ctx->scard_path, -1, utf8, sizeof(utf8), NULL, NULL))
		return FALSE;
	if (!freerdp_settings_set_string(s, FreeRDP_WinSCardModule, utf8))
		return FALSE;
	const char* params[] = { "smartcard" };
	if (!freerdp_client_add_device_channel(s, 1, params))
		return FALSE;
	WLog_INFO(RSX_TAG, "Smartcard: presmerovanie zapnuté (%s)", utf8);
	return TRUE;
}

static void rsx_scard_cleanup(rsxContext* ctx)
{
	if (ctx->scard_module)
	{
		rsx_scard_bind_fn bind = (rsx_scard_bind_fn)(void*)GetProcAddress(ctx->scard_module, "rsxscard_bind");
		if (bind)
			bind(NULL, NULL);
		FreeLibrary(ctx->scard_module);
		ctx->scard_module = NULL;
	}
	if (ctx->scard_path[0])
	{
		DeleteFileW(ctx->scard_path); /* ak ju FreeRDP ešte drží, zmaže sa pri ďalšom spojení */
		ctx->scard_path[0] = 0;
	}
}
#else
static BOOL rsx_scard_setup(rsxContext* ctx, rdpSettings* s)
{
	WINPR_UNUSED(ctx);
	WINPR_UNUSED(s);
	WLog_WARN(RSX_TAG, "Smartcard: presmerovanie cez agenta je podporované len na Windows");
	return FALSE;
}
static void rsx_scard_cleanup(rsxContext* ctx) { WINPR_UNUSED(ctx); }
#endif

static BOOL rsx_client_new(freerdp* instance, rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	instance->PreConnect = rsx_pre_connect;
	instance->LoadChannels = rsx_load_channels;
	instance->PostConnect = rsx_post_connect;
	instance->PostDisconnect = rsx_post_disconnect;
	instance->VerifyCertificateEx = rsx_verify_certificate;
	instance->VerifyChangedCertificateEx = rsx_verify_changed_certificate;
	instance->AuthenticateEx = rsx_authenticate;
	instance->LogonErrorInfo = rsx_logon_error_info;
	InitializeCriticalSection(&ctx->fb_lock);
	InitializeCriticalSection(&ctx->input_lock);
	InitializeCriticalSection(&ctx->clip_lock);
	InitializeCriticalSection(&ctx->win_lock);
	ctx->stop_event = CreateEvent(NULL, TRUE, FALSE, NULL);
	return ctx->stop_event != NULL;
}

static void rsx_client_free(freerdp* instance, rdpContext* context)
{
	rsxContext* ctx = ctx_of(context);
	WINPR_UNUSED(instance);
	if (ctx->stop_event)
		CloseHandle(ctx->stop_event);
	DeleteCriticalSection(&ctx->fb_lock);
	DeleteCriticalSection(&ctx->input_lock);
	DeleteCriticalSection(&ctx->clip_lock);
	DeleteCriticalSection(&ctx->win_lock);
	free(ctx->local_clip);
	rsx_scard_cleanup(ctx);
}

RSX_API void* RSX_CALL rsx_create(const rsx_callbacks* cb, void* user)
{
	RDP_CLIENT_ENTRY_POINTS ep = { 0 };
	ep.Size = sizeof(ep);
	ep.Version = RDP_CLIENT_INTERFACE_VERSION;
	ep.ContextSize = sizeof(rsxContext);
	ep.ClientNew = rsx_client_new;
	ep.ClientFree = rsx_client_free;
	rdpContext* context = freerdp_client_context_new(&ep);
	if (!context)
		return NULL;
	rsxContext* ctx = ctx_of(context);
	ctx->cb = *cb;
	ctx->user = user;
	return ctx;
}

static BOOL set_str(rdpSettings* s, FreeRDP_Settings_Keys_String k, const char* v)
{
	return freerdp_settings_set_string(s, k, v ? v : "");
}

RSX_API int32_t RSX_CALL rsx_run(void* h, const rsx_params* p)
{
	rsxContext* ctx = (rsxContext*)h;
	rdpContext* context = &ctx->common.context;
	freerdp* instance = context->instance;
	rdpSettings* s = context->settings;
	int32_t result = 0;

	set_str(s, FreeRDP_ServerHostname, p->host);
	freerdp_settings_set_uint32(s, FreeRDP_ServerPort, (UINT32)(p->port > 0 ? p->port : 3389));
	set_str(s, FreeRDP_Username, p->username);
	if (p->domain && *p->domain)
		set_str(s, FreeRDP_Domain, p->domain);
	set_str(s, FreeRDP_Password, p->password);
	freerdp_settings_set_uint32(s, FreeRDP_DesktopWidth, (UINT32)(p->width & ~1));
	freerdp_settings_set_uint32(s, FreeRDP_DesktopHeight, (UINT32)p->height);
	freerdp_settings_set_uint32(s, FreeRDP_ColorDepth, 32);
	set_str(s, FreeRDP_ClientHostname, p->client_name ? p->client_name : "RSX-Portal");
	freerdp_settings_set_bool(s, FreeRDP_IgnoreCertificate, p->ignore_cert ? TRUE : FALSE);
	freerdp_settings_set_bool(s, FreeRDP_AutoAcceptCertificate, p->ignore_cert ? TRUE : FALSE);
	freerdp_settings_set_bool(s, FreeRDP_SoftwareGdi, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_SupportDisplayControl, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_DynamicResolutionUpdate, TRUE);
	/* Grafický kanál RDPGFX (bez H.264 – dekódujeme softvérovo: RemoteFX progressive, planar, ClearCodec). */
	/* Predvolene klasický RemoteApp (bitmapové aktualizácie bez RDPGFX/HiDef) – server pri HiDef
	   neposiela polohu okien. RSX_RAIL_MODE=gfx zapne experimentálny režim RDPGFX+HiDef. */
	const char* rail_mode = getenv("RSX_RAIL_MODE");
	const BOOL legacy = !(rail_mode && strcmp(rail_mode, "gfx") == 0);
	/* RSX_RAIL_MODE=shell: bez RemoteApp – celá relácia s programom ako počiatočným shellom (experiment). */
	const BOOL shell_mode = rail_mode && strcmp(rail_mode, "shell") == 0;
	WLog_INFO(RSX_TAG, "graphics mode: %s", legacy ? "legacy" : "gfx+hidef");
	freerdp_settings_set_bool(s, FreeRDP_SupportGraphicsPipeline, !legacy);
	freerdp_settings_set_bool(s, FreeRDP_GfxH264, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxAVC444, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxAVC444v2, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxProgressive, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_GfxProgressiveV2, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectClipboard, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_AllowFontSmoothing, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_DisableWallpaper, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_AutoReconnectionEnabled, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_AudioPlayback, FALSE);

	const char* sec = p->security ? p->security : "nla";
	if (strcmp(sec, "any") != 0)
	{
		freerdp_settings_set_bool(s, FreeRDP_NlaSecurity, strcmp(sec, "nla") == 0);
		freerdp_settings_set_bool(s, FreeRDP_TlsSecurity, strcmp(sec, "tls") == 0);
		freerdp_settings_set_bool(s, FreeRDP_RdpSecurity, strcmp(sec, "rdp") == 0);
		freerdp_settings_set_bool(s, FreeRDP_ExtSecurity, FALSE);
	}

	if (shell_mode && p->remote_app && *p->remote_app)
	{
		const char* exe = getenv("RSX_SHELL_EXE");
		set_str(s, FreeRDP_AlternateShell, exe && *exe ? exe : p->remote_app);
		if (p->remote_app_dir && *p->remote_app_dir)
			set_str(s, FreeRDP_ShellWorkingDirectory, p->remote_app_dir);
		WLog_INFO(RSX_TAG, "shell mode: %s", exe && *exe ? exe : p->remote_app);
	}
	else if (p->remote_app && *p->remote_app)
	{
		freerdp_settings_set_bool(s, FreeRDP_RemoteApplicationMode, TRUE);
		freerdp_settings_set_bool(s, FreeRDP_RemoteAppLanguageBarSupported, TRUE);
		/* HiDef RemoteApp (ako mstsc): okná prichádzajú cez RDPGFX a skladáme ich podľa window orders. */
		freerdp_settings_set_bool(s, FreeRDP_HiDefRemoteApp, !legacy);
		freerdp_settings_set_bool(s, FreeRDP_AllowUnanouncedOrdersFromServer, TRUE);
		set_str(s, FreeRDP_RemoteApplicationProgram, p->remote_app);
		set_str(s, FreeRDP_RemoteApplicationName, p->remote_app);
		if (p->remote_app_args && *p->remote_app_args)
			set_str(s, FreeRDP_RemoteApplicationCmdLine, p->remote_app_args);
		if (p->remote_app_dir && *p->remote_app_dir)
			set_str(s, FreeRDP_RemoteApplicationWorkingDir, p->remote_app_dir);
	}

	if (p->drive_path && *p->drive_path)
	{
		const char* params[] = { "drive", p->drive_name ? p->drive_name : "Transfer", p->drive_path };
		freerdp_settings_set_bool(s, FreeRDP_DeviceRedirection, TRUE);
		/* RedirectDrives NEzapíname: FreeRDP by pridal aj „*“ = všetky disky servera (C:, D:, ...). */
		freerdp_settings_set_bool(s, FreeRDP_RedirectDrives, FALSE);
		freerdp_client_add_device_channel(s, 3, params);
	}

	if (p->smartcard && ctx->cb.on_scard)
	{
		/* bez kópie rsxscard.dll sa kanál nepridá – FreeRDP by inak použil čítačky na serveri portálu */
		if (!rsx_scard_setup(ctx, s))
			rsx_scard_cleanup(ctx);
	}

	{
		const BYTE* os = (const BYTE*)freerdp_settings_get_pointer(s, FreeRDP_OrderSupport);
		if (os)
			memcpy(ctx->order_support_default, os, 32);
		const char* op = getenv("RSX_ORDER_PATCH");
		ctx->order_patch = !(op && strcmp(op, "0") == 0);
		const rdpTransportIo* io = freerdp_get_io_callbacks(context);
		if (io && io->WritePdu && io->ReadPdu)
		{
			rsx_orig_io = *io;
			rdpTransportIo mine = *io;
			mine.WritePdu = rsx_write_pdu;
			mine.ReadPdu = rsx_read_pdu;
			if (!freerdp_set_io_callbacks(context, &mine))
				WLog_WARN(RSX_TAG, "freerdp_set_io_callbacks failed");
		}
	}

	if (!freerdp_connect(instance))
	{
		UINT32 err = freerdp_get_last_error(context);
		if (ctx->cb.on_state)
			ctx->cb.on_state(ctx->user, 2, err, freerdp_get_last_error_string(err));
		return -1;
	}

	while (!freerdp_shall_disconnect_context(context))
	{
		HANDLE handles[MAXIMUM_WAIT_OBJECTS] = { 0 };
		DWORD n = freerdp_get_event_handles(context, handles, ARRAYSIZE(handles) - 1);
		if (n == 0)
		{
			result = -2;
			break;
		}
		handles[n++] = ctx->stop_event;
		DWORD st = WaitForMultipleObjects(n, handles, FALSE, 250);
		if (st == WAIT_FAILED)
		{
			result = -3;
			break;
		}
		if (WaitForSingleObject(ctx->stop_event, 0) == WAIT_OBJECT_0)
			break;
		if (ctx->rail_retry_at && ctx->rail && GetTickCount64() >= ctx->rail_retry_at)
		{
			ctx->rail_retry_at = 0;
			UINT rc = client_rail_server_start_cmd(ctx->rail);
			if (rc != CHANNEL_RC_OK)
				WLog_WARN(RSX_TAG, "RAIL retry failed: 0x%08" PRIx32, rc);
		}
		if (ctx->work_area_pending && ctx->rail)
		{
			ctx->work_area_pending = FALSE;
			rsx_send_work_area(ctx);
		}
		if (ctx->recompose_pending)
		{
			InterlockedExchange(&ctx->recompose_pending, 0);
			rsx_recompose(ctx);
		}
		if (ctx->refresh_followup_at && GetTickCount64() >= ctx->refresh_followup_at)
		{
			ctx->refresh_followup_at = 0;
			rsx_schedule_refresh(ctx, 0);
			rsx_check_maximized(ctx);
		}
		if (ctx->remax_at && GetTickCount64() >= ctx->remax_at)
			rsx_finish_remaximize(ctx);
		if (ctx->refresh_pending && GetTickCount64() >= ctx->refresh_at)
		{
			InterlockedExchange(&ctx->refresh_pending, 0);
			rsx_do_refresh(ctx);
		}
		if (!freerdp_check_event_handles(context))
		{
			if (freerdp_get_last_error(context) == FREERDP_ERROR_SUCCESS)
				result = -4;
			break;
		}
	}

	UINT32 err = freerdp_get_last_error(context);
	UINT32 info = freerdp_error_info(instance);
	freerdp_disconnect(instance);
	ctx->connected = FALSE;
	if (ctx->cb.on_state)
		ctx->cb.on_state(ctx->user, 2, info ? info : err,
		                 info ? freerdp_get_error_info_string(info) : freerdp_get_last_error_string(err));
	return result;
}

RSX_API void RSX_CALL rsx_stop(void* h)
{
	rsxContext* ctx = (rsxContext*)h;
	if (!ctx)
		return;
	SetEvent(ctx->stop_event);
	freerdp_abort_connect_context(&ctx->common.context);
}

RSX_API void RSX_CALL rsx_free(void* h)
{
	rsxContext* ctx = (rsxContext*)h;
	if (ctx)
		freerdp_client_context_free(&ctx->common.context);
}

RSX_API const uint8_t* RSX_CALL rsx_fb_lock(void* h, int32_t* width, int32_t* height, int32_t* stride)
{
	rsxContext* ctx = (rsxContext*)h;
	rdpGdi* gdi;
	EnterCriticalSection(&ctx->fb_lock);
	gdi = ctx->common.context.gdi;
	if (!ctx->connected || !gdi || !gdi->primary_buffer)
	{
		*width = *height = *stride = 0;
		return NULL;
	}
	*width = (int32_t)gdi->width;
	*height = (int32_t)gdi->height;
	*stride = (int32_t)gdi->stride;
	return gdi->primary_buffer;
}

RSX_API void RSX_CALL rsx_fb_unlock(void* h)
{
	rsxContext* ctx = (rsxContext*)h;
	LeaveCriticalSection(&ctx->fb_lock);
}

RSX_API void RSX_CALL rsx_mouse(void* h, int32_t x, int32_t y, int32_t buttons)
{
	rsxContext* ctx = (rsxContext*)h;
	rdpInput* input;
	if (!ctx->connected)
		return;
	input = ctx->common.context.input;
	if (x < 0) x = 0;
	if (y < 0) y = 0;
	EnterCriticalSection(&ctx->input_lock);
	int32_t prev = ctx->last_buttons;
	freerdp_input_send_mouse_event(input, PTR_FLAGS_MOVE, (UINT16)x, (UINT16)y);
	struct { int32_t mask; UINT16 flag; } map[] = { { 1, PTR_FLAGS_BUTTON1 }, { 2, PTR_FLAGS_BUTTON3 }, { 4, PTR_FLAGS_BUTTON2 } };
	for (size_t i = 0; i < 3; i++)
	{
		BOOL was = (prev & map[i].mask) != 0, is = (buttons & map[i].mask) != 0;
		if (was != is)
			freerdp_input_send_mouse_event(input, (UINT16)(map[i].flag | (is ? PTR_FLAGS_DOWN : 0)), (UINT16)x, (UINT16)y);
	}
	/* koliesko: Guacamole posiela tlačidlá 8 (hore) a 16 (dole) ako stlačenie */
	if ((buttons & 8) && !(prev & 8))
		freerdp_input_send_mouse_event(input, PTR_FLAGS_WHEEL | 0x0078, (UINT16)x, (UINT16)y);
	if ((buttons & 16) && !(prev & 16))
		freerdp_input_send_mouse_event(input, PTR_FLAGS_WHEEL | PTR_FLAGS_WHEEL_NEGATIVE | 0x0088, (UINT16)x, (UINT16)y);
	ctx->last_buttons = buttons;
	LeaveCriticalSection(&ctx->input_lock);
}

RSX_API void RSX_CALL rsx_key_scancode(void* h, uint32_t scancode, int32_t extended, int32_t down)
{
	rsxContext* ctx = (rsxContext*)h;
	if (!ctx->connected)
		return;
	EnterCriticalSection(&ctx->input_lock);
	freerdp_input_send_keyboard_event_ex(ctx->common.context.input, down ? TRUE : FALSE, FALSE,
	                                     MAKE_RDP_SCANCODE(scancode, extended ? TRUE : FALSE));
	LeaveCriticalSection(&ctx->input_lock);
}

RSX_API void RSX_CALL rsx_key_unicode(void* h, uint32_t cp, int32_t down)
{
	rsxContext* ctx = (rsxContext*)h;
	rdpInput* input;
	UINT16 flags = down ? 0 : KBD_FLAGS_RELEASE;
	if (!ctx->connected)
		return;
	input = ctx->common.context.input;
	EnterCriticalSection(&ctx->input_lock);
	if (cp > 0xFFFF)
	{
		cp -= 0x10000;
		freerdp_input_send_unicode_keyboard_event(input, flags, (UINT16)(0xD800 + (cp >> 10)));
		freerdp_input_send_unicode_keyboard_event(input, flags, (UINT16)(0xDC00 + (cp & 0x3FF)));
	}
	else
		freerdp_input_send_unicode_keyboard_event(input, flags, (UINT16)cp);
	LeaveCriticalSection(&ctx->input_lock);
}

/* Synchronize event: server prevezme stav Caps/Num/Scroll Lock z klienta. Bez neho relácia drží stav
 * z predošlého pripojenia a aplikácie hlásia zapnutý Caps Lock, hoci na PC zapnutý nie je. */
RSX_API void RSX_CALL rsx_key_sync(void* h, uint32_t flags)
{
	rsxContext* ctx = (rsxContext*)h;
	if (!ctx->connected)
		return;
	EnterCriticalSection(&ctx->input_lock);
	freerdp_input_send_synchronize_event(ctx->common.context.input,
	                                     flags & (KBD_SYNC_SCROLL_LOCK | KBD_SYNC_NUM_LOCK | KBD_SYNC_CAPS_LOCK));
	LeaveCriticalSection(&ctx->input_lock);
}

RSX_API void RSX_CALL rsx_resize(void* h, int32_t width, int32_t height)
{
	rsxContext* ctx = (rsxContext*)h;
	DISPLAY_CONTROL_MONITOR_LAYOUT layout = { 0 };
	if (!ctx->connected || !ctx->disp)
		return;
	width &= ~1;
	if (width < 200) width = 200;
	if (height < 200) height = 200;
	if (width > 8192) width = 8192;
	if (height > 8192) height = 8192;
	layout.Flags = DISPLAY_CONTROL_MONITOR_PRIMARY;
	layout.Width = (UINT32)width;
	layout.Height = (UINT32)height;
	layout.Orientation = ORIENTATION_LANDSCAPE;
	layout.DesktopScaleFactor = 100;
	layout.DeviceScaleFactor = 100;
	layout.PhysicalWidth = (UINT32)width * 254 / 960;
	layout.PhysicalHeight = (UINT32)height * 254 / 960;
	EnterCriticalSection(&ctx->input_lock);
	ctx->disp->SendMonitorLayout(ctx->disp, 1, &layout);
	LeaveCriticalSection(&ctx->input_lock);
}

RSX_API void RSX_CALL rsx_window_command(void* h, uint32_t id, int32_t cmd)
{
	rsxContext* ctx = (rsxContext*)h;
	if (!ctx->connected || !ctx->rail)
		return;
	EnterCriticalSection(&ctx->input_lock);
	if (cmd == 1)
	{
		RAIL_ACTIVATE_ORDER act = { 0 };
		act.windowId = id;
		act.enabled = TRUE;
		if (ctx->rail->ClientActivate)
			ctx->rail->ClientActivate(ctx->rail, &act);
	}
	else
	{
		RAIL_SYSCOMMAND_ORDER sc = { 0 };
		sc.windowId = id;
		switch (cmd)
		{
			case 2: sc.command = SC_MINIMIZE; break;
			case 3: sc.command = SC_MAXIMIZE; break;
			case 4: sc.command = SC_RESTORE; break;
			case 5: sc.command = SC_CLOSE; break;
			default: sc.command = 0; break;
		}
		if (sc.command && ctx->rail->ClientSystemCommand)
			ctx->rail->ClientSystemCommand(ctx->rail, &sc);
		/* obnovené okno má dostať aj fokus */
		if (cmd == 4 && ctx->rail->ClientActivate)
		{
			RAIL_ACTIVATE_ORDER act = { 0 };
			act.windowId = id;
			act.enabled = TRUE;
			ctx->rail->ClientActivate(ctx->rail, &act);
		}
	}
	LeaveCriticalSection(&ctx->input_lock);
	WLog_INFO(RSX_TAG, "RAIL window 0x%08" PRIx32 " command %" PRId32, id, cmd);
}

RSX_API int32_t RSX_CALL rsx_exec(void* h, const char* program, const char* args, const char* dir)
{
	rsxContext* ctx = (rsxContext*)h;
	if (!ctx->connected || !ctx->rail || !ctx->rail->ClientExecute || !program)
		return -1;
	RAIL_EXEC_ORDER exec = { 0 };
	exec.RemoteApplicationProgram = program;
	exec.RemoteApplicationArguments = args;
	exec.RemoteApplicationWorkingDir = dir;
	EnterCriticalSection(&ctx->input_lock);
	const UINT rc = ctx->rail->ClientExecute(ctx->rail, &exec);
	LeaveCriticalSection(&ctx->input_lock);
	WLog_INFO(RSX_TAG, "RAIL exec %s -> 0x%08" PRIx32, program, rc);
	return (int32_t)rc;
}

RSX_API void RSX_CALL rsx_set_clipboard(void* h, const char* utf8)
{
	rsxContext* ctx = (rsxContext*)h;
	EnterCriticalSection(&ctx->clip_lock);
	free(ctx->local_clip);
	ctx->local_clip = utf8 ? _strdup(utf8) : NULL;
	LeaveCriticalSection(&ctx->clip_lock);
	if (ctx->connected && ctx->cliprdr)
		rsx_clip_send_format_list(ctx);
}

/* Verzia + samotest šifier, ktoré RDS potrebuje (RC4 na licencovanie, MD4 na NTLM). */
static char rsx_version_buf[160];

RSX_API const char* RSX_CALL rsx_version(void)
{
	if (!rsx_version_buf[0])
	{
		BOOL rc4 = FALSE, md4 = FALSE;
		BYTE key[16] = { 0 };
		winpr_InitializeSSL(WINPR_SSL_INIT_DEFAULT);
		WINPR_RC4_CTX* r = winpr_RC4_New(key, sizeof(key));
		if (r)
		{
			rc4 = TRUE;
			winpr_RC4_Free(r);
		}
		WINPR_DIGEST_CTX* d = winpr_Digest_New();
		if (d)
		{
			md4 = winpr_Digest_Init(d, WINPR_MD_MD4);
			winpr_Digest_Free(d);
		}
		(void)sprintf_s(rsx_version_buf, sizeof(rsx_version_buf), "rsxrdp 0.3 / FreeRDP %s / RC4 %s, MD4 %s",
		                FREERDP_VERSION_FULL, rc4 ? "OK" : "CHYBA", md4 ? "OK" : "CHYBA");
	}
	return rsx_version_buf;
}
