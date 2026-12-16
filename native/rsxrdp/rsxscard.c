/*
 * rsxscard – náhradná WinSCard knižnica pre smartcard kanál FreeRDP (FreeRDP_WinSCardModule).
 *
 * FreeRDP volania čipovej karty z RDP servera (MS-RDPESC) nevykonáva na počítači portálu, ale cez túto
 * knižnicu. Tá ich zabalí do jednoduchého binárneho protokolu a cez rsxrdp → portál → prehliadač pošle
 * lokálnemu agentovi na klientskom PC, ktorý ich vykoná na skutočnej čítačke (winscard.dll).
 *
 * Každé RDP spojenie si načíta vlastnú kópiu tejto DLL (iný súbor = iný modul s vlastnými premennými),
 * a rsxrdp ju cez rsxscard_bind() naviaže na svoje spojenie. Obsah APDU (aj PIN) sa nikde nezapisuje do logu.
 *
 * Protokol (little-endian), rovnaký v agentovi (Rsx.PrintAgent/SmartCard):
 *   požiadavka: u8 verzia (1), u8 op, u16 0, polia podľa op
 *   odpoveď:    u32 návratový kód (LONG), pri úspechu polia podľa op
 *   typy: u32, u64, bytes = u32 dĺžka + dáta, str = bytes v UTF-8, list = u32 počet + str...
 */
#ifdef _WIN32

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define RSXSC_API __declspec(dllexport)

/* ---------- typy a konštanty WinSCard (bez winscard.h, aby sa naše exporty nebili s jeho deklaráciami) ---------- */
typedef ULONG_PTR SCARDCONTEXT;
typedef ULONG_PTR SCARDHANDLE;
typedef SCARDCONTEXT* LPSCARDCONTEXT;
typedef SCARDHANDLE* LPSCARDHANDLE;

typedef struct
{
	DWORD dwProtocol;
	DWORD cbPciLength;
} SCARD_IO_REQUEST, *LPSCARD_IO_REQUEST;
typedef const SCARD_IO_REQUEST* LPCSCARD_IO_REQUEST;

typedef struct
{
	LPCSTR szReader;
	LPVOID pvUserData;
	DWORD dwCurrentState;
	DWORD dwEventState;
	DWORD cbAtr;
	BYTE rgbAtr[36];
} SCARD_READERSTATEA, *LPSCARD_READERSTATEA;

typedef struct
{
	LPCWSTR szReader;
	LPVOID pvUserData;
	DWORD dwCurrentState;
	DWORD dwEventState;
	DWORD cbAtr;
	BYTE rgbAtr[36];
} SCARD_READERSTATEW, *LPSCARD_READERSTATEW;

typedef struct
{
	DWORD cbAtr;
	BYTE rgbAtr[36];
	BYTE rgbMask[36];
} SCARD_ATRMASK, *LPSCARD_ATRMASK;

/* winerror.h niektoré z nich už definuje (ako HRESULT) – prepíšeme ich na LONG */
#undef SCARD_S_SUCCESS
#undef SCARD_F_INTERNAL_ERROR
#undef SCARD_E_CANCELLED
#undef SCARD_E_INVALID_PARAMETER
#undef SCARD_E_NO_MEMORY
#undef SCARD_E_INSUFFICIENT_BUFFER
#undef SCARD_E_TIMEOUT
#undef SCARD_E_NO_SERVICE
#undef SCARD_E_UNSUPPORTED_FEATURE
#undef SCARD_E_COMM_DATA_LOST
#undef SCARD_W_CACHE_ITEM_NOT_FOUND
#define SCARD_S_SUCCESS ((LONG)0x00000000L)
#define SCARD_F_INTERNAL_ERROR ((LONG)0x80100001L)
#define SCARD_E_CANCELLED ((LONG)0x80100002L)
#define SCARD_E_INVALID_PARAMETER ((LONG)0x80100004L)
#define SCARD_E_NO_MEMORY ((LONG)0x80100006L)
#define SCARD_E_INSUFFICIENT_BUFFER ((LONG)0x80100008L)
#define SCARD_E_TIMEOUT ((LONG)0x8010000AL)
#define SCARD_E_NO_SERVICE ((LONG)0x8010001DL)
#define SCARD_E_UNSUPPORTED_FEATURE ((LONG)0x80100022L)
#define SCARD_E_COMM_DATA_LOST ((LONG)0x8010002FL)
#define SCARD_W_CACHE_ITEM_NOT_FOUND ((LONG)0x80100070L)
#define SCARD_AUTOALLOCATE ((DWORD)-1)

enum
{
	OP_ESTABLISH = 1,
	OP_RELEASE = 2,
	OP_ISVALID = 3,
	OP_LISTREADERS = 4,
	OP_LISTGROUPS = 5,
	OP_STATUSCHANGE = 6,
	OP_CANCEL = 7,
	OP_CONNECT = 8,
	OP_RECONNECT = 9,
	OP_DISCONNECT = 10,
	OP_BEGINTX = 11,
	OP_ENDTX = 12,
	OP_STATUS = 13,
	OP_TRANSMIT = 14,
	OP_CONTROL = 15,
	OP_GETATTRIB = 16,
	OP_SETATTRIB = 17,
	OP_DEVICETYPE = 18,
};

#define PROTO_VERSION 1
#define RESP_CAP (160u * 1024u)
/* Dlhé čakanie na zmenu stavu (často INFINITE) delíme na kratšie úseky, aby jedna požiadavka
 * nevisela v prehliadači a agentovi minúty a aby sa dal agent spustiť aj neskôr. */
#define STATUS_CHUNK_MS 5000u
#define CALL_TIMEOUT_MS 60000u
#define TRANSPORT_MARGIN_MS 15000u

/* ---------- naviazanie na RDP spojenie ---------- */
typedef int32_t(__cdecl* rsxscard_transport_fn)(void* user, const uint8_t* req, uint32_t req_len, uint8_t* resp,
                                                uint32_t resp_cap, uint32_t* resp_len, uint32_t timeout_ms);

static CRITICAL_SECTION g_lock;
static rsxscard_transport_fn g_fn;
static void* g_user;
static HANDLE g_started; /* SCardAccessStartedEvent: služba „beží“ vždy */

/* počítadlo zrušení pre kontext (SCardCancel prerušuje aj čakanie medzi úsekmi) */
#define MAX_CANCEL 64
static struct
{
	SCARDCONTEXT ctx;
	volatile LONG gen;
} g_cancel[MAX_CANCEL];

/* pamäť pridelená cez SCARD_AUTOALLOCATE – SCardFreeMemory uvoľní len to, čo sme pridelili my */
typedef struct alloc_node
{
	struct alloc_node* next;
	void* ptr;
} alloc_node;
static alloc_node* g_allocs;

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
	(void)inst;
	(void)reserved;
	if (reason == DLL_PROCESS_ATTACH)
	{
		InitializeCriticalSection(&g_lock);
		g_started = CreateEventW(NULL, TRUE, TRUE, NULL);
	}
	else if (reason == DLL_PROCESS_DETACH && reserved == NULL)
	{
		while (g_allocs)
		{
			alloc_node* n = g_allocs;
			g_allocs = n->next;
			free(n->ptr);
			free(n);
		}
		if (g_started)
			CloseHandle(g_started);
		DeleteCriticalSection(&g_lock);
	}
	return TRUE;
}

RSXSC_API void __cdecl rsxscard_bind(rsxscard_transport_fn fn, void* user)
{
	EnterCriticalSection(&g_lock);
	g_fn = fn;
	g_user = user;
	LeaveCriticalSection(&g_lock);
}

static void* track_alloc(size_t n)
{
	void* p = malloc(n ? n : 1);
	alloc_node* node = (alloc_node*)malloc(sizeof(alloc_node));
	if (!p || !node)
	{
		free(p);
		free(node);
		return NULL;
	}
	EnterCriticalSection(&g_lock);
	node->ptr = p;
	node->next = g_allocs;
	g_allocs = node;
	LeaveCriticalSection(&g_lock);
	return p;
}

static BOOL track_free(const void* p)
{
	BOOL found = FALSE;
	EnterCriticalSection(&g_lock);
	for (alloc_node** pp = &g_allocs; *pp; pp = &(*pp)->next)
	{
		if ((*pp)->ptr == p)
		{
			alloc_node* n = *pp;
			*pp = n->next;
			free(n->ptr);
			free(n);
			found = TRUE;
			break;
		}
	}
	LeaveCriticalSection(&g_lock);
	return found;
}

static volatile LONG* cancel_slot(SCARDCONTEXT ctx, BOOL create)
{
	volatile LONG* r = NULL;
	EnterCriticalSection(&g_lock);
	for (int i = 0; i < MAX_CANCEL; i++)
		if (g_cancel[i].ctx == ctx)
		{
			r = &g_cancel[i].gen;
			break;
		}
	if (!r && create)
		for (int i = 0; i < MAX_CANCEL; i++)
			if (g_cancel[i].ctx == 0)
			{
				g_cancel[i].ctx = ctx;
				g_cancel[i].gen = 0;
				r = &g_cancel[i].gen;
				break;
			}
	LeaveCriticalSection(&g_lock);
	return r;
}

static void cancel_forget(SCARDCONTEXT ctx)
{
	EnterCriticalSection(&g_lock);
	for (int i = 0; i < MAX_CANCEL; i++)
		if (g_cancel[i].ctx == ctx)
			g_cancel[i].ctx = 0;
	LeaveCriticalSection(&g_lock);
}

static LONG cancel_gen(SCARDCONTEXT ctx)
{
	volatile LONG* g = cancel_slot(ctx, FALSE);
	return g ? InterlockedCompareExchange(g, 0, 0) : 0;
}

/* ---------- serializácia ---------- */
typedef struct
{
	uint8_t* p;
	size_t len, cap;
	BOOL fail;
} wbuf;

static void w_raw(wbuf* b, const void* d, size_t n)
{
	if (b->fail)
		return;
	if (b->len + n > b->cap)
	{
		size_t nc = b->cap ? b->cap * 2 : 256;
		while (nc < b->len + n)
			nc *= 2;
		uint8_t* np = (uint8_t*)realloc(b->p, nc);
		if (!np)
		{
			b->fail = TRUE;
			return;
		}
		b->p = np;
		b->cap = nc;
	}
	if (n)
		memcpy(b->p + b->len, d, n);
	b->len += n;
}
static void w_u8(wbuf* b, uint8_t v) { w_raw(b, &v, 1); }
static void w_u32(wbuf* b, uint32_t v)
{
	uint8_t t[4] = { (uint8_t)v, (uint8_t)(v >> 8), (uint8_t)(v >> 16), (uint8_t)(v >> 24) };
	w_raw(b, t, 4);
}
static void w_u64(wbuf* b, uint64_t v)
{
	w_u32(b, (uint32_t)v);
	w_u32(b, (uint32_t)(v >> 32));
}
static void w_bytes(wbuf* b, const void* d, uint32_t n)
{
	w_u32(b, n);
	w_raw(b, d, n);
}
static void w_str(wbuf* b, const char* s) { w_bytes(b, s, s ? (uint32_t)strlen(s) : 0); }
static void w_head(wbuf* b, uint8_t op)
{
	w_u8(b, PROTO_VERSION);
	w_u8(b, op);
	w_u8(b, 0);
	w_u8(b, 0);
}

typedef struct
{
	const uint8_t* p;
	size_t len, pos;
	BOOL fail;
} rbuf;

static const uint8_t* r_raw(rbuf* r, size_t n)
{
	if (r->fail || r->len - r->pos < n)
	{
		r->fail = TRUE;
		return NULL;
	}
	const uint8_t* p = r->p + r->pos;
	r->pos += n;
	return p;
}
static uint32_t r_u32(rbuf* r)
{
	const uint8_t* p = r_raw(r, 4);
	return p ? (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24) : 0;
}
static uint64_t r_u64(rbuf* r)
{
	uint64_t lo = r_u32(r);
	uint64_t hi = r_u32(r);
	return lo | (hi << 32);
}
static const uint8_t* r_bytes(rbuf* r, uint32_t* n)
{
	*n = r_u32(r);
	const uint8_t* p = r_raw(r, *n);
	if (!p)
		*n = 0;
	return p;
}

/* Pošle požiadavku a vráti návratový kód; pri úspechu je *out nastavené na zvyšok odpovede (volajúci uvoľní resp). */
static LONG call(wbuf* req, uint8_t** resp, rbuf* out, uint32_t timeout_ms)
{
	*resp = NULL;
	if (req->fail)
	{
		free(req->p);
		return SCARD_E_NO_MEMORY;
	}
	rsxscard_transport_fn fn;
	void* user;
	EnterCriticalSection(&g_lock);
	fn = g_fn;
	user = g_user;
	LeaveCriticalSection(&g_lock);
	if (!fn)
	{
		free(req->p);
		return SCARD_E_NO_SERVICE;
	}
	uint8_t* buf = (uint8_t*)malloc(RESP_CAP);
	if (!buf)
	{
		free(req->p);
		return SCARD_E_NO_MEMORY;
	}
	uint32_t n = 0;
	int32_t rc = fn(user, req->p, (uint32_t)req->len, buf, RESP_CAP, &n, timeout_ms);
	SecureZeroMemory(req->p, req->len); /* môže obsahovať APDU s PIN */
	free(req->p);
	req->p = NULL;
	if (rc != 0 || n < 4)
	{
		SecureZeroMemory(buf, RESP_CAP);
		free(buf);
		return SCARD_E_NO_SERVICE;
	}
	*resp = buf;
	out->p = buf;
	out->len = n;
	out->pos = 0;
	out->fail = FALSE;
	return (LONG)r_u32(out);
}

static void done(uint8_t* resp)
{
	if (resp)
	{
		SecureZeroMemory(resp, RESP_CAP);
		free(resp);
	}
}

/* ---------- výstup podľa pravidiel WinSCard (NULL = len dĺžka, AUTOALLOCATE, malý buffer) ---------- */
static LONG put_out(const void* data, DWORD units, DWORD unit_size, void* out, LPDWORD pcount)
{
	if (!pcount)
		return SCARD_E_INVALID_PARAMETER;
	if (!out)
	{
		*pcount = units;
		return SCARD_S_SUCCESS;
	}
	if (*pcount == SCARD_AUTOALLOCATE)
	{
		void* p = track_alloc((size_t)units * unit_size);
		if (!p)
			return SCARD_E_NO_MEMORY;
		if (units)
			memcpy(p, data, (size_t)units * unit_size);
		*(void**)out = p;
		*pcount = units;
		return SCARD_S_SUCCESS;
	}
	if (*pcount < units)
	{
		*pcount = units;
		return SCARD_E_INSUFFICIENT_BUFFER;
	}
	if (units)
		memcpy(out, data, (size_t)units * unit_size);
	*pcount = units;
	return SCARD_S_SUCCESS;
}

/* zoznam reťazcov z odpovede → multi-string UTF-8 (končí dvojitou nulou) */
static char* read_list_utf8(rbuf* r, DWORD* nbytes)
{
	uint32_t count = r_u32(r);
	wbuf b = { 0 };
	for (uint32_t i = 0; i < count && !r->fail; i++)
	{
		uint32_t n = 0;
		const uint8_t* s = r_bytes(r, &n);
		if (!s || n == 0)
			continue;
		w_raw(&b, s, n);
		w_u8(&b, 0);
	}
	if (b.len == 0)
		w_u8(&b, 0);
	w_u8(&b, 0);
	if (b.fail || r->fail)
	{
		free(b.p);
		return NULL;
	}
	*nbytes = (DWORD)b.len;
	return (char*)b.p;
}

static WCHAR* utf8_multi_to_wide(const char* s, DWORD nbytes, DWORD* nchars)
{
	int n = MultiByteToWideChar(CP_UTF8, 0, s, (int)nbytes, NULL, 0);
	if (n <= 0)
		return NULL;
	WCHAR* w = (WCHAR*)malloc((size_t)n * sizeof(WCHAR));
	if (!w)
		return NULL;
	MultiByteToWideChar(CP_UTF8, 0, s, (int)nbytes, w, n);
	*nchars = (DWORD)n;
	return w;
}

static char* wide_to_utf8(LPCWSTR w)
{
	if (!w)
		return NULL;
	int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
	if (n <= 0)
		return NULL;
	char* s = (char*)malloc((size_t)n);
	if (s)
		WideCharToMultiByte(CP_UTF8, 0, w, -1, s, n, NULL, NULL);
	return s;
}

/* ANSI reťazce od FreeRDP sú v praxi ASCII názvy čítačiek; prevedieme cez aktuálnu kódovú stránku */
static char* ansi_to_utf8(LPCSTR a)
{
	if (!a)
		return NULL;
	int n = MultiByteToWideChar(CP_ACP, 0, a, -1, NULL, 0);
	if (n <= 0)
		return NULL;
	WCHAR* w = (WCHAR*)malloc((size_t)n * sizeof(WCHAR));
	if (!w)
		return NULL;
	MultiByteToWideChar(CP_ACP, 0, a, -1, w, n);
	char* s = wide_to_utf8(w);
	free(w);
	return s;
}

static char* utf8_multi_to_ansi(const char* s, DWORD nbytes, DWORD* nout)
{
	DWORD nw = 0;
	WCHAR* w = utf8_multi_to_wide(s, nbytes, &nw);
	if (!w)
		return NULL;
	int n = WideCharToMultiByte(CP_ACP, 0, w, (int)nw, NULL, 0, NULL, NULL);
	char* a = n > 0 ? (char*)malloc((size_t)n) : NULL;
	if (a)
		WideCharToMultiByte(CP_ACP, 0, w, (int)nw, a, n, NULL, NULL);
	free(w);
	*nout = (DWORD)n;
	return a;
}

/* multi-string skupín na vstupe (W/A) → zoznam v požiadavke */
static void w_groups_w(wbuf* b, LPCWSTR groups)
{
	uint32_t count = 0;
	for (LPCWSTR g = groups; g && *g; g += wcslen(g) + 1)
		count++;
	w_u32(b, count);
	for (LPCWSTR g = groups; g && *g; g += wcslen(g) + 1)
	{
		char* s = wide_to_utf8(g);
		w_str(b, s);
		free(s);
	}
}
static void w_groups_a(wbuf* b, LPCSTR groups)
{
	uint32_t count = 0;
	for (LPCSTR g = groups; g && *g; g += strlen(g) + 1)
		count++;
	w_u32(b, count);
	for (LPCSTR g = groups; g && *g; g += strlen(g) + 1)
	{
		char* s = ansi_to_utf8(g);
		w_str(b, s);
		free(s);
	}
}

static LONG list_out(rbuf* r, BOOL wide, void* out, LPDWORD pcch)
{
	DWORD nbytes = 0;
	char* multi = read_list_utf8(r, &nbytes);
	if (!multi)
		return SCARD_F_INTERNAL_ERROR;
	LONG rc;
	if (wide)
	{
		DWORD nw = 0;
		WCHAR* w = utf8_multi_to_wide(multi, nbytes, &nw);
		rc = w ? put_out(w, nw, sizeof(WCHAR), out, pcch) : SCARD_E_NO_MEMORY;
		free(w);
	}
	else
	{
		DWORD na = 0;
		char* a = utf8_multi_to_ansi(multi, nbytes, &na);
		rc = a ? put_out(a, na, 1, out, pcch) : SCARD_E_NO_MEMORY;
		free(a);
	}
	free(multi);
	return rc;
}

/* ---------- jednoduché volania s jedným handle ---------- */
static LONG simple_call(uint8_t op, uint64_t h, const uint32_t* extra, int nextra)
{
	wbuf b = { 0 };
	w_head(&b, op);
	w_u64(&b, h);
	for (int i = 0; i < nextra; i++)
		w_u32(&b, extra[i]);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	done(resp);
	return rc;
}

/* ================= exporty WinSCard ================= */

RSXSC_API LONG WINAPI SCardEstablishContext(DWORD dwScope, LPCVOID r1, LPCVOID r2, LPSCARDCONTEXT phContext)
{
	(void)r1;
	(void)r2;
	if (!phContext)
		return SCARD_E_INVALID_PARAMETER;
	wbuf b = { 0 };
	w_head(&b, OP_ESTABLISH);
	w_u32(&b, dwScope);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		*phContext = (SCARDCONTEXT)r_u64(&r);
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
		else
			cancel_slot(*phContext, TRUE);
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardReleaseContext(SCARDCONTEXT hContext)
{
	cancel_forget(hContext);
	return simple_call(OP_RELEASE, hContext, NULL, 0);
}

RSXSC_API LONG WINAPI SCardIsValidContext(SCARDCONTEXT hContext) { return simple_call(OP_ISVALID, hContext, NULL, 0); }

static LONG list_readers(SCARDCONTEXT h, BOOL wide, const void* groups, void* out, LPDWORD pcch)
{
	wbuf b = { 0 };
	w_head(&b, OP_LISTREADERS);
	w_u64(&b, h);
	if (wide)
		w_groups_w(&b, (LPCWSTR)groups);
	else
		w_groups_a(&b, (LPCSTR)groups);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
		rc = list_out(&r, wide, out, pcch);
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardListReadersA(SCARDCONTEXT h, LPCSTR mszGroups, LPSTR mszReaders, LPDWORD pcchReaders)
{
	return list_readers(h, FALSE, mszGroups, mszReaders, pcchReaders);
}
RSXSC_API LONG WINAPI SCardListReadersW(SCARDCONTEXT h, LPCWSTR mszGroups, LPWSTR mszReaders, LPDWORD pcchReaders)
{
	return list_readers(h, TRUE, mszGroups, mszReaders, pcchReaders);
}

static LONG list_groups(SCARDCONTEXT h, BOOL wide, void* out, LPDWORD pcch)
{
	wbuf b = { 0 };
	w_head(&b, OP_LISTGROUPS);
	w_u64(&b, h);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
		rc = list_out(&r, wide, out, pcch);
	done(resp);
	return rc;
}
RSXSC_API LONG WINAPI SCardListReaderGroupsA(SCARDCONTEXT h, LPSTR mszGroups, LPDWORD pcchGroups)
{
	return list_groups(h, FALSE, mszGroups, pcchGroups);
}
RSXSC_API LONG WINAPI SCardListReaderGroupsW(SCARDCONTEXT h, LPWSTR mszGroups, LPDWORD pcchGroups)
{
	return list_groups(h, TRUE, mszGroups, pcchGroups);
}

/* Jeden úsek čakania na zmenu stavu. names = UTF-8 názvy čítačiek. */
static LONG status_change_once(SCARDCONTEXT h, DWORD timeout, char** names, DWORD* current, DWORD* cbAtr, BYTE (*atr)[36],
                               DWORD* event, DWORD n)
{
	wbuf b = { 0 };
	w_head(&b, OP_STATUSCHANGE);
	w_u64(&b, h);
	w_u32(&b, timeout);
	w_u32(&b, n);
	for (DWORD i = 0; i < n; i++)
	{
		w_str(&b, names[i]);
		w_u32(&b, current[i]);
		w_bytes(&b, atr[i], cbAtr[i] > 36 ? 36 : cbAtr[i]);
	}
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, timeout + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		for (DWORD i = 0; i < n && !r.fail; i++)
		{
			event[i] = r_u32(&r);
			uint32_t len = 0;
			const uint8_t* a = r_bytes(&r, &len);
			if (len > 36)
				len = 36;
			cbAtr[i] = len;
			if (a && len)
				memcpy(atr[i], a, len);
		}
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
	}
	done(resp);
	return rc;
}

static LONG status_change(SCARDCONTEXT h, DWORD timeout, char** names, DWORD* current, DWORD* cbAtr, BYTE (*atr)[36],
                          DWORD* event, DWORD n)
{
	LONG gen = cancel_gen(h);
	ULONGLONG start = GetTickCount64();
	for (;;)
	{
		DWORD left = timeout;
		if (timeout != INFINITE)
		{
			ULONGLONG el = GetTickCount64() - start;
			left = el >= timeout ? 0 : (DWORD)(timeout - el);
		}
		DWORD chunk = left > STATUS_CHUNK_MS ? STATUS_CHUNK_MS : left;
		LONG rc = status_change_once(h, chunk, names, current, cbAtr, atr, event, n);
		if (cancel_gen(h) != gen)
			return SCARD_E_CANCELLED;
		if (rc == SCARD_E_NO_SERVICE)
		{
			/* agent nebeží alebo prehliadač je odpojený: počkáme (aby server nevolal dookola) a skúsime znova */
			for (DWORD w = 0; w < chunk; w += 100)
			{
				Sleep(100);
				if (cancel_gen(h) != gen)
					return SCARD_E_CANCELLED;
			}
			rc = SCARD_E_TIMEOUT;
		}
		if (rc != SCARD_E_TIMEOUT)
			return rc;
		if (timeout != INFINITE && GetTickCount64() - start >= timeout)
			return SCARD_E_TIMEOUT;
	}
}

#define MAX_READERS 32

RSXSC_API LONG WINAPI SCardGetStatusChangeW(SCARDCONTEXT h, DWORD dwTimeout, LPSCARD_READERSTATEW rg, DWORD cReaders)
{
	if (cReaders > MAX_READERS || (cReaders && !rg))
		return SCARD_E_INVALID_PARAMETER;
	char* names[MAX_READERS] = { 0 };
	DWORD current[MAX_READERS], cbAtr[MAX_READERS], event[MAX_READERS];
	BYTE atr[MAX_READERS][36];
	for (DWORD i = 0; i < cReaders; i++)
	{
		names[i] = wide_to_utf8(rg[i].szReader);
		current[i] = rg[i].dwCurrentState;
		cbAtr[i] = rg[i].cbAtr > 36 ? 36 : rg[i].cbAtr;
		memcpy(atr[i], rg[i].rgbAtr, 36);
	}
	LONG rc = status_change(h, dwTimeout, names, current, cbAtr, atr, event, cReaders);
	for (DWORD i = 0; i < cReaders; i++)
	{
		if (rc == SCARD_S_SUCCESS)
		{
			rg[i].dwEventState = event[i];
			rg[i].cbAtr = cbAtr[i];
			memcpy(rg[i].rgbAtr, atr[i], 36);
		}
		free(names[i]);
	}
	return rc;
}

RSXSC_API LONG WINAPI SCardGetStatusChangeA(SCARDCONTEXT h, DWORD dwTimeout, LPSCARD_READERSTATEA rg, DWORD cReaders)
{
	if (cReaders > MAX_READERS || (cReaders && !rg))
		return SCARD_E_INVALID_PARAMETER;
	char* names[MAX_READERS] = { 0 };
	DWORD current[MAX_READERS], cbAtr[MAX_READERS], event[MAX_READERS];
	BYTE atr[MAX_READERS][36];
	for (DWORD i = 0; i < cReaders; i++)
	{
		names[i] = ansi_to_utf8(rg[i].szReader);
		current[i] = rg[i].dwCurrentState;
		cbAtr[i] = rg[i].cbAtr > 36 ? 36 : rg[i].cbAtr;
		memcpy(atr[i], rg[i].rgbAtr, 36);
	}
	LONG rc = status_change(h, dwTimeout, names, current, cbAtr, atr, event, cReaders);
	for (DWORD i = 0; i < cReaders; i++)
	{
		if (rc == SCARD_S_SUCCESS)
		{
			rg[i].dwEventState = event[i];
			rg[i].cbAtr = cbAtr[i];
			memcpy(rg[i].rgbAtr, atr[i], 36);
		}
		free(names[i]);
	}
	return rc;
}

RSXSC_API LONG WINAPI SCardCancel(SCARDCONTEXT hContext)
{
	volatile LONG* g = cancel_slot(hContext, FALSE);
	if (g)
		InterlockedIncrement(g);
	LONG rc = simple_call(OP_CANCEL, hContext, NULL, 0);
	return rc == SCARD_E_NO_SERVICE ? SCARD_S_SUCCESS : rc;
}

static LONG connect_utf8(SCARDCONTEXT h, const char* reader, DWORD share, DWORD pref, LPSCARDHANDLE phCard, LPDWORD proto)
{
	if (!reader || !phCard)
		return SCARD_E_INVALID_PARAMETER;
	wbuf b = { 0 };
	w_head(&b, OP_CONNECT);
	w_u64(&b, h);
	w_str(&b, reader);
	w_u32(&b, share);
	w_u32(&b, pref);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		*phCard = (SCARDHANDLE)r_u64(&r);
		DWORD p = r_u32(&r);
		if (proto)
			*proto = p;
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardConnectW(SCARDCONTEXT h, LPCWSTR szReader, DWORD dwShareMode, DWORD dwPreferredProtocols,
                                    LPSCARDHANDLE phCard, LPDWORD pdwActiveProtocol)
{
	char* s = wide_to_utf8(szReader);
	LONG rc = connect_utf8(h, s, dwShareMode, dwPreferredProtocols, phCard, pdwActiveProtocol);
	free(s);
	return rc;
}

RSXSC_API LONG WINAPI SCardConnectA(SCARDCONTEXT h, LPCSTR szReader, DWORD dwShareMode, DWORD dwPreferredProtocols,
                                    LPSCARDHANDLE phCard, LPDWORD pdwActiveProtocol)
{
	char* s = ansi_to_utf8(szReader);
	LONG rc = connect_utf8(h, s, dwShareMode, dwPreferredProtocols, phCard, pdwActiveProtocol);
	free(s);
	return rc;
}

RSXSC_API LONG WINAPI SCardReconnect(SCARDHANDLE hCard, DWORD dwShareMode, DWORD dwPreferredProtocols,
                                     DWORD dwInitialization, LPDWORD pdwActiveProtocol)
{
	wbuf b = { 0 };
	w_head(&b, OP_RECONNECT);
	w_u64(&b, hCard);
	w_u32(&b, dwShareMode);
	w_u32(&b, dwPreferredProtocols);
	w_u32(&b, dwInitialization);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		DWORD p = r_u32(&r);
		if (pdwActiveProtocol)
			*pdwActiveProtocol = p;
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardDisconnect(SCARDHANDLE hCard, DWORD dwDisposition)
{
	uint32_t e[1] = { dwDisposition };
	return simple_call(OP_DISCONNECT, hCard, e, 1);
}

RSXSC_API LONG WINAPI SCardBeginTransaction(SCARDHANDLE hCard) { return simple_call(OP_BEGINTX, hCard, NULL, 0); }

RSXSC_API LONG WINAPI SCardEndTransaction(SCARDHANDLE hCard, DWORD dwDisposition)
{
	uint32_t e[1] = { dwDisposition };
	return simple_call(OP_ENDTX, hCard, e, 1);
}

RSXSC_API LONG WINAPI SCardCancelTransaction(SCARDHANDLE hCard)
{
	(void)hCard;
	return SCARD_E_UNSUPPORTED_FEATURE;
}

static LONG status_common(SCARDHANDLE hCard, BOOL wide, void* names, LPDWORD pcch, LPDWORD pdwState, LPDWORD pdwProtocol,
                          LPBYTE pbAtr, LPDWORD pcbAtr)
{
	wbuf b = { 0 };
	w_head(&b, OP_STATUS);
	w_u64(&b, hCard);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		/* zoznam mien najprv prečítame do pamäte, potom stav, protokol a ATR */
		size_t mark = r.pos;
		uint32_t count = r_u32(&r);
		for (uint32_t i = 0; i < count && !r.fail; i++)
		{
			uint32_t n;
			r_bytes(&r, &n);
		}
		DWORD state = r_u32(&r);
		DWORD proto = r_u32(&r);
		uint32_t atrLen = 0;
		const uint8_t* atr = r_bytes(&r, &atrLen);
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
		else
		{
			if (pdwState)
				*pdwState = state;
			if (pdwProtocol)
				*pdwProtocol = proto;
			if (pcch)
			{
				rbuf lr = r;
				lr.pos = mark;
				rc = list_out(&lr, wide, names, pcch);
			}
			if (rc == SCARD_S_SUCCESS && pcbAtr)
				rc = put_out(atr, atrLen, 1, pbAtr, pcbAtr);
		}
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardStatusW(SCARDHANDLE hCard, LPWSTR mszReaderNames, LPDWORD pcchReaderLen, LPDWORD pdwState,
                                   LPDWORD pdwProtocol, LPBYTE pbAtr, LPDWORD pcbAtrLen)
{
	return status_common(hCard, TRUE, mszReaderNames, pcchReaderLen, pdwState, pdwProtocol, pbAtr, pcbAtrLen);
}

RSXSC_API LONG WINAPI SCardStatusA(SCARDHANDLE hCard, LPSTR mszReaderNames, LPDWORD pcchReaderLen, LPDWORD pdwState,
                                   LPDWORD pdwProtocol, LPBYTE pbAtr, LPDWORD pcbAtrLen)
{
	return status_common(hCard, FALSE, mszReaderNames, pcchReaderLen, pdwState, pdwProtocol, pbAtr, pcbAtrLen);
}

RSXSC_API LONG WINAPI SCardState(SCARDHANDLE hCard, LPDWORD pdwState, LPDWORD pdwProtocol, LPBYTE pbAtr, LPDWORD pcbAtrLen)
{
	return status_common(hCard, TRUE, NULL, NULL, pdwState, pdwProtocol, pbAtr, pcbAtrLen);
}

static volatile LONG g_transmits;

RSXSC_API LONG WINAPI SCardTransmit(SCARDHANDLE hCard, LPCSCARD_IO_REQUEST pioSendPci, const BYTE* pbSendBuffer,
                                    DWORD cbSendLength, LPSCARD_IO_REQUEST pioRecvPci, LPBYTE pbRecvBuffer,
                                    LPDWORD pcbRecvLength)
{
	if (!pcbRecvLength || (cbSendLength && !pbSendBuffer))
		return SCARD_E_INVALID_PARAMETER;
	wbuf b = { 0 };
	w_head(&b, OP_TRANSMIT);
	w_u64(&b, hCard);
	w_u32(&b, pioSendPci ? pioSendPci->dwProtocol : 0);
	w_bytes(&b, pbSendBuffer, cbSendLength);
	w_u32(&b, *pcbRecvLength);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	InterlockedIncrement(&g_transmits);
	if (rc == SCARD_S_SUCCESS)
	{
		DWORD proto = r_u32(&r);
		uint32_t n = 0;
		const uint8_t* d = r_bytes(&r, &n);
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
		else
		{
			if (pioRecvPci)
			{
				pioRecvPci->dwProtocol = proto;
				pioRecvPci->cbPciLength = sizeof(SCARD_IO_REQUEST);
			}
			if (!pbRecvBuffer)
				*pcbRecvLength = n;
			else if (*pcbRecvLength < n)
			{
				*pcbRecvLength = n;
				rc = SCARD_E_INSUFFICIENT_BUFFER;
			}
			else
			{
				if (n)
					memcpy(pbRecvBuffer, d, n);
				*pcbRecvLength = n;
			}
		}
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardGetTransmitCount(SCARDHANDLE hCard, LPDWORD pcTransmitCount)
{
	(void)hCard;
	if (!pcTransmitCount)
		return SCARD_E_INVALID_PARAMETER;
	*pcTransmitCount = (DWORD)InterlockedCompareExchange(&g_transmits, 0, 0);
	return SCARD_S_SUCCESS;
}

RSXSC_API LONG WINAPI SCardControl(SCARDHANDLE hCard, DWORD dwControlCode, LPCVOID lpInBuffer, DWORD cbInBufferSize,
                                   LPVOID lpOutBuffer, DWORD cbOutBufferSize, LPDWORD lpBytesReturned)
{
	wbuf b = { 0 };
	w_head(&b, OP_CONTROL);
	w_u64(&b, hCard);
	w_u32(&b, dwControlCode);
	w_bytes(&b, lpInBuffer, lpInBuffer ? cbInBufferSize : 0);
	w_u32(&b, cbOutBufferSize);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		uint32_t n = 0;
		const uint8_t* d = r_bytes(&r, &n);
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
		else if (n > cbOutBufferSize || (n && !lpOutBuffer))
			rc = SCARD_E_INSUFFICIENT_BUFFER;
		else
		{
			if (n)
				memcpy(lpOutBuffer, d, n);
			if (lpBytesReturned)
				*lpBytesReturned = n;
		}
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardGetAttrib(SCARDHANDLE hCard, DWORD dwAttrId, LPBYTE pbAttr, LPDWORD pcbAttrLen)
{
	wbuf b = { 0 };
	w_head(&b, OP_GETATTRIB);
	w_u64(&b, hCard);
	w_u32(&b, dwAttrId);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		uint32_t n = 0;
		const uint8_t* d = r_bytes(&r, &n);
		rc = r.fail ? SCARD_F_INTERNAL_ERROR : put_out(d, n, 1, pbAttr, pcbAttrLen);
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardSetAttrib(SCARDHANDLE hCard, DWORD dwAttrId, const BYTE* pbAttr, DWORD cbAttrLen)
{
	wbuf b = { 0 };
	w_head(&b, OP_SETATTRIB);
	w_u64(&b, hCard);
	w_u32(&b, dwAttrId);
	w_bytes(&b, pbAttr, pbAttr ? cbAttrLen : 0);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	done(resp);
	return rc;
}

static LONG device_type(SCARDCONTEXT h, const char* reader, LPDWORD pdwDeviceTypeId)
{
	if (!reader || !pdwDeviceTypeId)
		return SCARD_E_INVALID_PARAMETER;
	wbuf b = { 0 };
	w_head(&b, OP_DEVICETYPE);
	w_u64(&b, h);
	w_str(&b, reader);
	uint8_t* resp;
	rbuf r;
	LONG rc = call(&b, &resp, &r, CALL_TIMEOUT_MS + TRANSPORT_MARGIN_MS);
	if (rc == SCARD_S_SUCCESS)
	{
		*pdwDeviceTypeId = r_u32(&r);
		if (r.fail)
			rc = SCARD_F_INTERNAL_ERROR;
	}
	done(resp);
	return rc;
}

RSXSC_API LONG WINAPI SCardGetDeviceTypeIdW(SCARDCONTEXT h, LPCWSTR szReaderName, LPDWORD pdwDeviceTypeId)
{
	char* s = wide_to_utf8(szReaderName);
	LONG rc = device_type(h, s, pdwDeviceTypeId);
	free(s);
	return rc;
}

RSXSC_API LONG WINAPI SCardGetDeviceTypeIdA(SCARDCONTEXT h, LPCSTR szReaderName, LPDWORD pdwDeviceTypeId)
{
	char* s = ansi_to_utf8(szReaderName);
	LONG rc = device_type(h, s, pdwDeviceTypeId);
	free(s);
	return rc;
}

RSXSC_API LONG WINAPI SCardFreeMemory(SCARDCONTEXT hContext, LPCVOID pvMem)
{
	(void)hContext;
	if (pvMem)
		track_free(pvMem);
	return SCARD_S_SUCCESS;
}

RSXSC_API HANDLE WINAPI SCardAccessStartedEvent(void) { return g_started; }

RSXSC_API void WINAPI SCardReleaseStartedEvent(void) {}

/* Cache kariet (minidriver si ňou šetrí čítanie z karty): nič neukladáme, karta sa vždy prečíta. */
RSXSC_API LONG WINAPI SCardReadCacheW(SCARDCONTEXT h, GUID* id, DWORD fresh, LPWSTR name, PBYTE data, DWORD* len)
{
	(void)h, (void)id, (void)fresh, (void)name, (void)data, (void)len;
	return SCARD_W_CACHE_ITEM_NOT_FOUND;
}
RSXSC_API LONG WINAPI SCardReadCacheA(SCARDCONTEXT h, GUID* id, DWORD fresh, LPSTR name, PBYTE data, DWORD* len)
{
	(void)h, (void)id, (void)fresh, (void)name, (void)data, (void)len;
	return SCARD_W_CACHE_ITEM_NOT_FOUND;
}
RSXSC_API LONG WINAPI SCardWriteCacheW(SCARDCONTEXT h, GUID* id, DWORD fresh, LPWSTR name, PBYTE data, DWORD len)
{
	(void)h, (void)id, (void)fresh, (void)name, (void)data, (void)len;
	return SCARD_S_SUCCESS;
}
RSXSC_API LONG WINAPI SCardWriteCacheA(SCARDCONTEXT h, GUID* id, DWORD fresh, LPSTR name, PBYTE data, DWORD len)
{
	(void)h, (void)id, (void)fresh, (void)name, (void)data, (void)len;
	return SCARD_S_SUCCESS;
}

RSXSC_API LONG WINAPI SCardGetReaderIconW(SCARDCONTEXT h, LPCWSTR name, LPBYTE icon, LPDWORD len)
{
	(void)h, (void)name, (void)icon, (void)len;
	return SCARD_E_UNSUPPORTED_FEATURE;
}
RSXSC_API LONG WINAPI SCardGetReaderIconA(SCARDCONTEXT h, LPCSTR name, LPBYTE icon, LPDWORD len)
{
	(void)h, (void)name, (void)icon, (void)len;
	return SCARD_E_UNSUPPORTED_FEATURE;
}

/* Správa skupín a čítačiek a vyhľadávanie kariet sa pri presmerovaní nepoužíva. */
#define RSX_UNSUPPORTED_1(name, t1)                                \
	RSXSC_API LONG WINAPI name(SCARDCONTEXT h, t1 a)               \
	{                                                              \
		(void)h, (void)a;                                          \
		return SCARD_E_UNSUPPORTED_FEATURE;                        \
	}
#define RSX_UNSUPPORTED_2(name, t1, t2)                            \
	RSXSC_API LONG WINAPI name(SCARDCONTEXT h, t1 a, t2 b)         \
	{                                                              \
		(void)h, (void)a, (void)b;                                 \
		return SCARD_E_UNSUPPORTED_FEATURE;                        \
	}

RSX_UNSUPPORTED_1(SCardIntroduceReaderGroupA, LPCSTR)
RSX_UNSUPPORTED_1(SCardIntroduceReaderGroupW, LPCWSTR)
RSX_UNSUPPORTED_1(SCardForgetReaderGroupA, LPCSTR)
RSX_UNSUPPORTED_1(SCardForgetReaderGroupW, LPCWSTR)
RSX_UNSUPPORTED_2(SCardIntroduceReaderA, LPCSTR, LPCSTR)
RSX_UNSUPPORTED_2(SCardIntroduceReaderW, LPCWSTR, LPCWSTR)
RSX_UNSUPPORTED_1(SCardForgetReaderA, LPCSTR)
RSX_UNSUPPORTED_1(SCardForgetReaderW, LPCWSTR)
RSX_UNSUPPORTED_2(SCardAddReaderToGroupA, LPCSTR, LPCSTR)
RSX_UNSUPPORTED_2(SCardAddReaderToGroupW, LPCWSTR, LPCWSTR)
RSX_UNSUPPORTED_2(SCardRemoveReaderFromGroupA, LPCSTR, LPCSTR)
RSX_UNSUPPORTED_2(SCardRemoveReaderFromGroupW, LPCWSTR, LPCWSTR)

RSXSC_API LONG WINAPI SCardLocateCardsA(SCARDCONTEXT h, LPCSTR cards, LPSCARD_READERSTATEA rg, DWORD n)
{
	(void)h, (void)cards, (void)rg, (void)n;
	return SCARD_E_UNSUPPORTED_FEATURE;
}
RSXSC_API LONG WINAPI SCardLocateCardsW(SCARDCONTEXT h, LPCWSTR cards, LPSCARD_READERSTATEW rg, DWORD n)
{
	(void)h, (void)cards, (void)rg, (void)n;
	return SCARD_E_UNSUPPORTED_FEATURE;
}
RSXSC_API LONG WINAPI SCardLocateCardsByATRA(SCARDCONTEXT h, LPSCARD_ATRMASK m, DWORD nm, LPSCARD_READERSTATEA rg, DWORD n)
{
	(void)h, (void)m, (void)nm, (void)rg, (void)n;
	return SCARD_E_UNSUPPORTED_FEATURE;
}
RSXSC_API LONG WINAPI SCardLocateCardsByATRW(SCARDCONTEXT h, LPSCARD_ATRMASK m, DWORD nm, LPSCARD_READERSTATEW rg, DWORD n)
{
	(void)h, (void)m, (void)nm, (void)rg, (void)n;
	return SCARD_E_UNSUPPORTED_FEATURE;
}

#endif /* _WIN32 */
