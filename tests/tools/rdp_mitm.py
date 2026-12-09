"""Diagnostický TLS proxy pre RDP (len pre CI test): zaznamená PDU, ktoré klient (mstsc) posiela serveru.

Funguje len bez NLA (server s UserAuthentication=0, klient s enablecredsspsupport:i:0).
Vypíše hex prvých PDU klienta (MCS Connect Initial, Client Info, Confirm Active) a počty typov
fast-path aktualizácií zo servera – na porovnanie s naším klientom.
"""
import socket, ssl, sys, threading, time

LISTEN, TARGET = int(sys.argv[1]), (sys.argv[2], int(sys.argv[3]))
CERT, KEY, SECONDS = sys.argv[4], sys.argv[5], int(sys.argv[6])

def recv_exact(s, n):
    b = b''
    while len(b) < n:
        c = s.recv(n - len(b))
        if not c:
            raise EOFError
        b += c
    return b

def read_pdu(s):
    h = recv_exact(s, 2)
    if h[0] == 3:
        h += recv_exact(s, 2)
        ln = (h[2] << 8) | h[3]
    else:
        ln = h[1]
        if ln & 0x80:
            h += recv_exact(s, 1)
            ln = ((ln & 0x7F) << 8) | h[2]
    return h + recv_exact(s, ln - len(h))

fp_counts = {}
def pump(src, dst, name):
    n = 0
    try:
        while True:
            p = read_pdu(src)
            dst.sendall(p)
            n += 1
            if name == 'C>S' and p[0] == 3 and n <= 40:
                # Client Info PDU (SEC_INFO_PKT) obsahuje heslo – vypíšeme len príznaky
                o = 7 + 6
                if len(p) > o:
                    o += 2 if p[o] & 0x80 else 1
                if len(p) > o + 12 and p[7] >> 2 == 25 and p[o] & 0x40:
                    print(f'{name} #{n} CLIENT INFO flags {p[o + 8:o + 12][::-1].hex()} (obsah vynechaný)', flush=True)
                else:
                    print(f'{name} #{n} len {len(p)} {p[:2000].hex()}', flush=True)
            elif name == 'S>C' and p[0] != 3 and (p[0] & 0xC0) == 0:
                o = 2 if not p[1] & 0x80 else 3
                while o + 3 <= len(p):
                    hdr = p[o]; o += 1
                    if (hdr >> 6) & 3 == 2: o += 1
                    size = p[o] | (p[o + 1] << 8); o += 2
                    fp_counts[hdr & 15] = fp_counts.get(hdr & 15, 0) + 1
                    o += size
            elif name == 'S>C' and p[0] == 3 and n <= 60:
                print(f'{name} #{n} len {len(p)} {p[:300].hex()}', flush=True)
    except Exception as e:
        print(f'{name} koniec: {e!r}', flush=True)

srv = socket.socket(); srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind(('127.0.0.1', LISTEN)); srv.listen(1); srv.settimeout(SECONDS)
c, _ = srv.accept()
t = socket.create_connection(TARGET)
cr = read_pdu(c); print('X.224 CR', cr.hex(), flush=True); t.sendall(cr)
cc = read_pdu(t); print('X.224 CC', cc.hex(), flush=True); c.sendall(cc)
sctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); sctx.load_cert_chain(CERT, KEY)
cctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT); cctx.check_hostname = False; cctx.verify_mode = ssl.CERT_NONE
cs = sctx.wrap_socket(c, server_side=True)
ts = cctx.wrap_socket(t)
threading.Thread(target=pump, args=(cs, ts, 'C>S'), daemon=True).start()
threading.Thread(target=pump, args=(ts, cs, 'S>C'), daemon=True).start()
end = time.time() + SECONDS
while time.time() < end:
    time.sleep(10)
    print('fast-path zo servera podľa typu:', dict(sorted(fp_counts.items())), flush=True)
