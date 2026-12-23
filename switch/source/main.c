// SilkSync - sync the Hollow Knight: Silksong save between this Switch and a PC over Wi-Fi.
// The PC companion (SilkSync.exe) converts formats and merges achievements; this app reads and
// writes the save, keeps backups on the SD card, and talks to the PC.
#include <switch.h>
#include <stdio.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#include <dirent.h>
#include <errno.h>
#include <time.h>
#include <math.h>
#include <unistd.h>
#include <fcntl.h>
#include <poll.h>
#include <sys/stat.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include "gfx.h"

#define SILKSONG_TID 0x010013C00E930000ULL
#define PORT 47810
#define MAGIC 0x59534B53u /* "SKSY" */
#define CMD_HELLO 1
#define CMD_PUSH 2
#define CMD_PULL 3
#define CMD_LIST_BACKUPS 4   /* PC backups list */
#define CMD_PULL_BACKUP 5    /* a PC backup, converted for this Switch */
#define CMD_RESTORE_PC 6     /* put a PC backup back on the PC */
#define BACKUP_ROOT "sdmc:/switch/SilkSync/backups"
#define CONFIG_PATH "sdmc:/config/silksync/pc.txt"
#define KEEP_BACKUPS 30
#define MAX_USERS 8

// ================================================================ byte buffer / archive
typedef struct { u8 *p; size_t len, cap; } Buf;
static void bufReserve(Buf *b, size_t add) {
    if (b->len + add <= b->cap) return;
    size_t c = b->cap ? b->cap : 65536;
    while (c < b->len + add) c *= 2;
    u8 *np = realloc(b->p, c); if (!np) abort();
    b->p = np; b->cap = c;
}
static void bufPut(Buf *b, const void *d, size_t n) { bufReserve(b, n); memcpy(b->p + b->len, d, n); b->len += n; }
static void bufU16(Buf *b, u16 v) { bufPut(b, &v, 2); }
static void bufU32(Buf *b, u32 v) { bufPut(b, &v, 4); }
static void bufFree(Buf *b) { free(b->p); b->p = NULL; b->len = b->cap = 0; }

// Archive: u32 count, then per entry u16 nameLen, name, u32 size, data.
typedef struct { char name[256]; const u8 *data; u32 size; } Entry;
static int archiveParse(const u8 *p, size_t len, Entry **out) {
    if (len < 4) return -1;
    u32 count; memcpy(&count, p, 4); size_t o = 4;
    if (count > 4096) return -1;
    Entry *e = calloc(count ? count : 1, sizeof(Entry));
    for (u32 i = 0; i < count; i++) {
        u16 nl; u32 sz;
        if (o + 2 > len) goto bad;
        memcpy(&nl, p + o, 2); o += 2;
        if (nl == 0 || nl > 255 || o + nl > len) goto bad;
        memcpy(e[i].name, p + o, nl); e[i].name[nl] = 0; o += nl;
        if (o + 4 > len) goto bad;
        memcpy(&sz, p + o, 4); o += 4;
        if (sz > len - o) goto bad;
        e[i].data = p + o; e[i].size = sz; o += sz;
        if (strstr(e[i].name, "..") || e[i].name[0] == '/' || strchr(e[i].name, '\\')) goto bad;
    }
    *out = e; return (int)count;
bad:
    free(e); return -1;
}

// ================================================================ state
// hash: FNV-1a 64 of the save's plain JSON (the PC app sends the same for its saves), 0 = unknown.
typedef struct { bool have; double pct, hours; char ver[24]; char when[24]; char area[40]; unsigned long long hash; int masks, rosaries, shards; } Slot;
static unsigned long long fnv64(const u8 *d, size_t n) { unsigned long long h = 14695981039346656037ULL; for (size_t i = 0; i < n; i++) { h ^= d[i]; h *= 1099511628211ULL; } return h; }
static long long secsOf(double hours) { return llround(hours * 3600.0); }
// Exact play time: "28h 24m 13s".
static void fmtPlay(double hours, char *o, size_t n) { long long t = secsOf(hours); snprintf(o, n, "%lldh %02lldm %02llds", t / 3600, t / 60 % 60, t % 60); }
// A play-time difference: "45s", "3m 12s", "1h 05m 00s".
static void fmtDelta(long long t, char *o, size_t n) {
    if (t < 0) t = -t;
    if (t < 60) snprintf(o, n, "%llds", t);
    else if (t < 3600) snprintf(o, n, "%lldm %02llds", t / 60, t % 60);
    else snprintf(o, n, "%lldh %02lldm %02llds", t / 3600, t / 60 % 60, t % 60);
}
// Same save data? Falls back to equal play time only when a hash is unknown (an older PC app).
static bool sameSave(const Slot *a, const Slot *b) { return (a->hash && b->hash) ? a->hash == b->hash : secsOf(a->hours) == secsOf(b->hours); }
typedef struct { AccountUid uid; char nick[64], safe[64]; } User;
static User g_users[MAX_USERS];
static int g_userCount = 0, g_user = 0;
static Slot g_sw[5], g_pcSlots[5];          // index 1..4
static bool g_swRead = false;
static char g_pcName[160] = "", g_pcWarn[256] = "";
static struct in_addr g_pc; static bool g_havePc = false;
static u32 g_myIp = 0, g_mask = 0;           // network byte order
static char g_status[1400] = ""; static bool g_statusErr = false;
static PadState pad;
static bool g_mounted = false;

static void setStatus(bool err, const char *fmt, ...) {
    va_list ap; va_start(ap, fmt); vsnprintf(g_status, sizeof g_status, fmt, ap); va_end(ap); g_statusErr = err;
}

// ================================================================ areas
// romfs:/areas.txt: "Scene<TAB>Region" (exact respawn scene) or "Prefix*<TAB>Region" (longest prefix wins).
typedef struct { char key[48], region[40]; bool prefix; } AreaRule;
static AreaRule *g_areas = NULL; static int g_areaCount = 0;
static void loadAreas(void) {
    FILE *f = fopen("romfs:/areas.txt", "r"); if (!f) return;
    char line[160]; int cap = 0;
    while (fgets(line, sizeof line, f)) {
        if (line[0] == '#' || line[0] == '\n') continue;
        char *tab = strchr(line, '\t'); if (!tab) continue;
        *tab = 0; char *reg = tab + 1; reg[strcspn(reg, "\r\n")] = 0;
        if (g_areaCount == cap) { cap = cap ? cap * 2 : 128; g_areas = realloc(g_areas, cap * sizeof(AreaRule)); }
        AreaRule *a = &g_areas[g_areaCount++]; size_t kl = strlen(line);
        a->prefix = kl && line[kl - 1] == '*'; if (a->prefix) line[kl - 1] = 0;
        snprintf(a->key, sizeof a->key, "%s", line); snprintf(a->region, sizeof a->region, "%s", reg);
    }
    fclose(f);
}
// Region of a respawn scene, else the save's currentArea code made readable ("BONE_FOREST" -> "Bone Forest").
static void areaName(const char *scene, const char *code, char *out, size_t n) {
    out[0] = 0; size_t best = 0;
    for (int i = 0; i < g_areaCount && scene[0]; i++) {
        AreaRule *a = &g_areas[i];
        if (!a->prefix && !strcmp(a->key, scene)) { snprintf(out, n, "%s", a->region); return; }
        size_t kl = strlen(a->key);
        if (a->prefix && kl > best && !strncmp(scene, a->key, kl)) { best = kl; snprintf(out, n, "%s", a->region); }
    }
    if (out[0] || !code[0]) return;
    size_t k = 0; bool up = true;
    for (const char *c = code; *c && k < n - 1; c++) {
        if (*c == '_') { out[k++] = ' '; up = true; continue; }
        out[k++] = up ? *c : (*c >= 'A' && *c <= 'Z' ? *c + 32 : *c); up = false;
    }
    out[k] = 0;
}
// How a backup compares with the saves now, e.g. "Same as your Switch  ·  3m 12s older than your PC".
// "Same" means identical save data; otherwise the exact play-time difference is shown.
// compact: "Switch: same  ·  PC: 3m 12s older", for when the long form doesn't fit.
static void compareText(const Slot *b, const Slot *sw, const Slot *pc, char *o, size_t n, bool *newer, bool compact) {
    const Slot *cur[2] = { sw, pc }; const char *nm[2] = { "Switch", "PC" };
    bool have[2], same[2]; long long d[2]; char ds[2][32]; *newer = false; o[0] = 0;
    for (int i = 0; i < 2; i++) {
        have[i] = cur[i] && cur[i]->have; same[i] = have[i] && sameSave(b, cur[i]);
        d[i] = have[i] ? secsOf(b->hours) - secsOf(cur[i]->hours) : 0;
        if (have[i] && !same[i] && d[i] > 0) *newer = true;
        fmtDelta(d[i], ds[i], sizeof ds[i]);
    }
    if (have[0] && have[1] && same[0] == same[1] && d[0] == d[1]) {   // both the same: one phrase
        if (same[0]) snprintf(o, n, "Same as your Switch and PC saves");
        else if (d[0] == 0) snprintf(o, n, "Different from your Switch and PC saves (same play time)");
        else snprintf(o, n, "%s %s than your Switch and PC saves", ds[0], d[0] < 0 ? "older" : "newer");
        return;
    }
    int l = 0;
    for (int i = 0; i < 2; i++) {
        if (!have[i]) continue;
        const char *sep = l ? "  \xC2\xB7  " : "";
        if (compact) {
            if (same[i]) l += snprintf(o + l, n - l, "%s%s: same", sep, nm[i]);
            else if (d[i] == 0) l += snprintf(o + l, n - l, "%s%s: different", sep, nm[i]);
            else l += snprintf(o + l, n - l, "%s%s: %s %s", sep, nm[i], ds[i], d[i] < 0 ? "older" : "newer");
        } else if (same[i]) l += snprintf(o + l, n - l, "%sSame as your %s", sep, nm[i]);
        else if (d[i] == 0) l += snprintf(o + l, n - l, "%sDifferent from your %s (same play time)", sep, nm[i]);
        else l += snprintf(o + l, n - l, "%s%s %s than your %s", sep, ds[i], d[i] < 0 ? "older" : "newer", nm[i]);
        if (l >= (int)n) break;
    }
}
// "[mask] 6   [rosary] 40   [shard] 17" on one line; draw=false only measures. Returns the width.
static int drawStats(int x, int y, const Slot *b, bool draw) {
    const int v[3] = { b->masks, b->rosaries, b->shards }; const IconId ic[3] = { ICO_MASK, ICO_ROSARY, ICO_SHARD };
    int w = 0;
    for (int i = 0; i < 3; i++) {
        char t[16]; snprintf(t, sizeof t, "%d", v[i]);
        if (draw) { drawIcon(ic[i], x + w, y + 1); drawText(F_SMALL, x + w + ICO_SIZE + 6, y, C_BONE, t); }
        w += ICO_SIZE + 6 + textWidth(F_SMALL, t) + (i < 2 ? 22 : 0);
    }
    return w;
}
// The "more play time" tag, right-aligned at x1.
static bool hasMoreTime(const Slot *a, const Slot *b) { return a->have && b->have && !sameSave(a, b) && secsOf(a->hours) > secsOf(b->hours); }
static void drawMoreTag(int x1, int y) {
    const char *t = "MORE PLAY TIME"; int tw = textWidth(F_SMALL, t);
    fillRound(x1 - tw - 24, y, tw + 24, 28, 14, C_CRIMSON);
    drawText(F_SMALL, x1 - tw - 12, y + 2, C_BONE, t);
}
// show[1..4] = the slots to list. Both cards list the same ones, so a slot is on the same row on each side.
// One or two slots get the large layout; three or four get two-line rows so that all of them fit.
static void drawCard(int x, int y, int w, int h, const char *title, const char *sub, const Slot *mine, const Slot *other, const bool *show, const char *empty) {
    fillRound(x, y, w, h, 18, COL(16, 6, 9, 200));
    strokeRound(x, y, w, h, 18, COL(237, 227, 209, 60));
    fillRect(x + 28, y + 68, w - 56, 1, COL(196, 40, 58, 140));
    drawText(F_HEAD, x + 28, y + 24, C_BONE, title);
    if (sub && *sub) { int sw = textWidth(F_SMALL, sub); drawText(F_SMALL, x + w - 28 - sw, y + 30, C_DIM, sub); }
    int any = 0, rows = 0;
    for (int s = 1; s <= 4; s++) { any += mine[s].have; rows += show[s]; }
    if (!any) { drawTextWrap(F_BODY, x + 28, y + 96, w - 56, C_DIM, empty); return; }
    bool small = rows > 2; int yy = y + (small ? 80 : 86), x1 = x + w - 28; const int rowH = small ? 63 : 126;
    for (int s = 1, row = 0; s <= 4; s++) {
        if (!show[s]) continue;
        const Slot *m = &mine[s]; char b[96], pt[32];
        if (small && row++) fillRect(x + 28, yy - 4, w - 56, 1, COL(237, 227, 209, 22));
        snprintf(b, sizeof b, "SLOT %d", s); drawText(F_SMALL, x + 28, yy + 2, C_DIM, b);
        if (!m->have) { drawText(F_BODY, x + (small ? 124 : 150), yy + (small ? 12 : 30), COL(237, 227, 209, 105), "Empty"); yy += rowH; continue; }
        fmtPlay(m->hours, pt, sizeof pt);
        bool more = hasMoreTime(m, &other[s]);
        if (small) {
            snprintf(b, sizeof b, "%.0f%%", m->pct); drawText(F_BOLD, x + 28, yy + 25, C_BONE, b);
            // line 1: play time, area, and always the game version; a long area gets the small font so that all of it fits
            char v[32]; snprintf(v, sizeof v, "v%s", m->ver); int vx = x1 - textWidth(F_SMALL, v);
            drawText(F_SMALL, vx, yy + 2, C_DIM, v);
            snprintf(b, sizeof b, "%s%s%s", pt, m->area[0] ? "  \xC2\xB7  " : "", m->area);
            bool fits = x + 124 + textWidth(F_BODY, b) + 12 <= vx; drawText(fits ? F_BODY : F_SMALL, x + 124, yy + (fits ? -2 : 2), C_BONE, b);
            // line 2: what the save holds, then the tag, or when it was saved (without "saved" if there is no room for it)
            int left = x + 124 + drawStats(x + 124, yy + 28, m, true) + 20;
            if (more) drawMoreTag(x1, yy + 27);
            else if (m->when[0]) {
                snprintf(b, sizeof b, "saved %s", m->when); const char *t = left + textWidth(F_SMALL, b) <= x1 ? b : m->when;
                drawText(F_SMALL, x1 - textWidth(F_SMALL, t), yy + 28, C_DIM, t);
            }
        } else {
            if (more) drawMoreTag(x1, yy);   // on the slot's title row
            snprintf(b, sizeof b, "%.0f%%", m->pct); drawText(F_BIG, x + 28, yy + 24, C_BONE, b);
            snprintf(b, sizeof b, "%s played%s%s", pt, m->area[0] ? "  \xC2\xB7  " : "", m->area);
            drawText(F_BODY, x + 150, yy + 30, C_BONE, b);
            // what the save holds, then the game version and when it was saved
            drawStats(x + 150, yy + 62, m, true);
            snprintf(b, sizeof b, "v%s%s%s", m->ver, m->when[0] ? "  \xC2\xB7  saved " : "", m->when);
            drawText(F_SMALL, x + 150, yy + 92, C_DIM, b);
        }
        yy += rowH;
    }
}

static void drawHints(void) {
    const char *l[7] = { "A", "Y", "X", "\xE2\x88\x92", "L" }, *t[7] = { "Send to PC", "Get from PC", "Refresh", "PC address", "Backups" };
    int n = 5;
    if (g_userCount == 0) { l[0] = "+"; t[0] = "Exit"; drawHintBar(l, t, 1); return; }   // no save to work with
    if (g_userCount > 1) { l[n] = "R"; t[n++] = "Switch user"; }
    l[n] = "+"; t[n++] = "Exit";
    drawHintBar(l, t, n);
}

static void drawScreen(void) {
    gfxBegin();
    drawLogo(48, 28);
    drawText(F_TITLE, 178, 40, C_BONE, "SILKSYNC");
    drawText(F_BODY, 182, 104, C_DIM, "Hollow Knight: Silksong  \xC2\xB7  Switch \xE2\x86\x94 PC save sync");
    char me[64]; snprintf(me, sizeof me, "This Switch: %s", g_myIp ? inet_ntoa((struct in_addr){ g_myIp }) : "no Wi-Fi");
    drawText(F_SMALL, SCR_W - 56 - textWidth(F_SMALL, me), 58, C_DIM, me);
    fillRect(56, 160, SCR_W - 112, 1, COL(196, 40, 58, 160));   // thread divider with a small knot
    fillCircle(SCR_W / 2, 160.5f, 4, C_CRIMSON);

    char swSub[96]; snprintf(swSub, sizeof swSub, "%s", g_userCount ? g_users[g_user].nick : "");
    bool show[5] = {0}; for (int s = 1; s <= 4; s++) show[s] = g_sw[s].have || g_pcSlots[s].have;
    drawCard(56, 186, 560, 336, "SWITCH", swSub, g_sw, g_pcSlots, show, !g_userCount ? "No Silksong save yet." : g_swRead ? "No save slots yet." : "Could not read the save.");
    drawCard(664, 186, 560, 336, "PC", g_havePc ? g_pcName : "not connected", g_pcSlots, g_sw, show,
             !g_userCount ? "" : g_havePc ? "No Silksong save on the PC yet." : "Open SilkSync on the PC, then press X. Or press \xE2\x88\x92 to type its address.");

    const char *msg = g_status[0] ? g_status : g_pcWarn;
    if (*msg) {
        bool err = g_status[0] ? g_statusErr : true;
        fillRound(56, 540, SCR_W - 112, 104, 14, COL(16, 6, 9, 215));
        fillRound(56, 540, 6, 104, 3, err ? C_CRIMSON : C_BONE);
        Col c = err ? COL(255, 200, 200, 255) : C_BONE;   // long messages switch to the small font so they fit the box
        if (wrapLines(F_BODY, SCR_W - 160, msg) <= 3) drawTextWrapN(F_BODY, 80, 548, SCR_W - 160, c, msg, 3);
        else drawTextWrapN(F_SMALL, 80, 543, SCR_W - 160, c, msg, 4);
    }
    drawHints();
}

typedef enum { DLG_WAIT, DLG_CONFIRM, DLG_OK } Dialog;   // no buttons / Confirm + Cancel / OK
static void overlay(const char *title, const char *body, Dialog kind) {
    drawScreen();
    fillRect(0, 0, SCR_W, SCR_H, COL(6, 2, 4, 170));
    // as tall as the text needs; very long texts get a wider box and the small font
    FontId f = F_BODY; int w = 760, h, foot = kind == DLG_WAIT ? 24 : 98, minH = kind == DLG_WAIT ? 190 : kind == DLG_OK ? 240 : 330;
    h = 92 + wrapLines(f, w - 72, body) * fontLine(f) + foot;
    if (h > 640) { f = F_SMALL; w = 1100; h = 92 + wrapLines(f, w - 72, body) * fontLine(f) + foot; }
    if (h < minH) h = minH;
    if (h > 700) h = 700;
    int x = (SCR_W - w) / 2, y = (SCR_H - h) / 2 - 20; if (y < 10) y = 10;
    fillRound(x, y, w, h, 22, COL(24, 9, 13, 245));
    strokeRound(x, y, w, h, 22, COL(196, 40, 58, 200));
    drawText(F_HEAD, x + 36, y + 30, C_BONE, title);
    fillRect(x + 36, y + 74, w - 72, 1, COL(196, 40, 58, 160));
    drawTextWrapN(f, x + 36, y + 92, w - 72, C_BONE, body, (h - 92 - foot) / fontLine(f));
    if (kind != DLG_WAIT) {   // buttons centred along the bottom of the dialog
        const char *yes = kind == DLG_OK ? "OK" : "Confirm";
        int bw = buttonWidth(yes) + (kind == DLG_OK ? 0 : 48 + buttonWidth("Cancel")), bx = x + (w - bw) / 2, by = y + h - 58;
        fillRect(x + 36, by - 16, w - 72, 1, COL(237, 227, 209, 40));
        drawButton(bx, by, "A", yes, NULL);
        if (kind == DLG_CONFIRM) drawButton(bx + buttonWidth(yes) + 48, by, "B", "Cancel", NULL);
    }
    gfxPresent();
}

// Waits for one of these buttons. Directions repeat while they are held, for the backups list.
static u64 waitButtons(u64 mask) {
    const u64 dirs = HidNpadButton_AnyUp | HidNpadButton_AnyDown | HidNpadButton_AnyLeft | HidNpadButton_AnyRight;
    static PadRepeater rep; static bool ready = false;
    if (!ready) { padRepeaterInitialize(&rep, 24, 5); ready = true; }
    while (appletMainLoop()) {
        padUpdate(&pad); padRepeaterUpdate(&rep, padGetButtons(&pad) & dirs);
        u64 k = padGetButtonsDown(&pad) | padRepeaterGetButtons(&rep);
        if (k & mask) return k;
        svcSleepThread(16000000);
    }
    return HidNpadButton_Plus;
}
static bool confirmed(void) { return waitButtons(HidNpadButton_A | HidNpadButton_B | HidNpadButton_Plus) & HidNpadButton_A; }
// A result too long for the box under the cards is shown in full first.
static void showLongStatus(void) {
    if (!g_status[0] || wrapLines(F_SMALL, SCR_W - 160, g_status) <= 4) return;
    overlay(g_statusErr ? "THAT DIDN'T WORK" : "DONE", g_status, DLG_OK);
    waitButtons(HidNpadButton_A | HidNpadButton_B | HidNpadButton_Plus);
}

// ================================================================ save access
static Result mountSave(void) {
    if (g_mounted) return 0;
    if (g_userCount == 0) return MAKERESULT(Module_Libnx, LibnxError_NotFound);
    FsFileSystem fs;
    Result rc = fsOpen_SaveData(&fs, SILKSONG_TID, g_users[g_user].uid);
    if (R_FAILED(rc)) return rc;
    if (fsdevMountDevice("save", fs) == -1) { fsFsClose(&fs); return MAKERESULT(Module_Libnx, LibnxError_NotFound); }
    g_mounted = true; return 0;
}
static void unmountSave(void) { if (g_mounted) { fsdevUnmountDevice("save"); g_mounted = false; } }

static void findUsers(void) {
    AccountUid uids[MAX_USERS]; s32 n = 0;
    if (R_FAILED(accountListAllUsers(uids, MAX_USERS, &n))) return;
    for (s32 i = 0; i < n; i++) {
        FsFileSystem fs;
        if (R_FAILED(fsOpen_SaveData(&fs, SILKSONG_TID, uids[i]))) continue;
        fsFsClose(&fs);
        User *u = &g_users[g_userCount++];
        u->uid = uids[i]; strcpy(u->nick, "?");
        AccountProfile prof; AccountProfileBase base;
        if (R_SUCCEEDED(accountGetProfile(&prof, uids[i]))) {
            if (R_SUCCEEDED(accountProfileGet(&prof, NULL, &base))) snprintf(u->nick, sizeof u->nick, "%s", base.nickname);
            accountProfileClose(&prof);
        }
        // a copy that is safe in a folder name (FAT forbids \ / : * ? " < > |)
        int k = 0; for (const char *c = u->nick; *c && k < 63; c++) u->safe[k++] = (strchr("\\/:*?\"<>|", *c) || (u8)*c < 32) ? '_' : *c;
        u->safe[k] = 0; if (!k) strcpy(u->safe, "user");
    }
    AccountUid last;   // start with the user who last used the console
    if (R_SUCCEEDED(accountGetLastOpenedUser(&last))) for (int i = 0; i < g_userCount; i++) if (!memcmp(&g_users[i].uid, &last, sizeof last)) g_user = i;
}

static bool readFile(const char *path, Buf *out) {
    FILE *f = fopen(path, "rb"); if (!f) return false;
    u8 tmp[16384]; size_t n;
    while ((n = fread(tmp, 1, sizeof tmp, f)) > 0) bufPut(out, tmp, n);
    bool ok = !ferror(f); fclose(f); return ok;
}
// root is "save:" or a folder; rel is the path inside it ("" for the top).
static int packDir(const char *root, const char *rel, Buf *ar, u32 *count) {
    char path[768];
    if (rel[0] || root[strlen(root) - 1] == ':') snprintf(path, sizeof path, "%s/%s", root, rel); else snprintf(path, sizeof path, "%s", root);
    DIR *d = opendir(path); if (!d) return -1;
    struct dirent *de; int rc = 0;
    while ((de = readdir(d))) {
        if (!strcmp(de->d_name, ".") || !strcmp(de->d_name, "..")) continue;
        char r[512]; snprintf(r, sizeof r, "%s%s%s", rel, rel[0] ? "/" : "", de->d_name);
        char full[900]; snprintf(full, sizeof full, "%s/%s", root, r);
        struct stat st;
        if (stat(full, &st) == 0 && S_ISDIR(st.st_mode)) { if (packDir(root, r, ar, count) != 0) rc = -1; continue; }
        Buf data = {0};
        if (!readFile(full, &data)) { rc = -1; bufFree(&data); continue; }
        u16 nl = (u16)strlen(r);
        bufU16(ar, nl); bufPut(ar, r, nl); bufU32(ar, (u32)data.len); bufPut(ar, data.p, data.len);
        bufFree(&data); (*count)++;
    }
    closedir(d); return rc;
}
// Reads the whole save into an archive; fails if any file could not be read.
static bool packFolder(const char *root, Buf *ar) {
    ar->len = 0; bufU32(ar, 0);
    u32 count = 0;
    if (packDir(root, "", ar, &count) != 0) return false;
    memcpy(ar->p, &count, 4);
    return count > 0;
}
static bool packSave(Buf *ar) { return packFolder("save:", ar); }

static void mkdirs(const char *path) {
    char tmp[800]; snprintf(tmp, sizeof tmp, "%s", path);
    char *start = strchr(tmp, '/'); if (!start) return;
    for (char *p = start + 1; *p; p++) if (*p == '/') { *p = 0; mkdir(tmp, 0777); *p = '/'; }
}
static bool writeFile(const char *path, const u8 *d, size_t n) {
    mkdirs(path);
    FILE *f = fopen(path, "wb"); if (!f) return false;
    bool ok = fwrite(d, 1, n, f) == n;
    if (fclose(f) != 0) ok = false;
    return ok;
}

static void localStamp(char *o, size_t n) {
    u64 now = 0; TimeCalendarTime ct = {0}; TimeCalendarAdditionalInfo ai;
    if (R_SUCCEEDED(timeGetCurrentTime(TimeType_UserSystemClock, &now)) && R_SUCCEEDED(timeToCalendarTimeWithMyRule(now, &ct, &ai)))
        snprintf(o, n, "%04d-%02d-%02d_%02d-%02d-%02d", ct.year, ct.month, ct.day, ct.hour, ct.minute, ct.second);
    else { time_t t = time(NULL); strftime(o, n, "%Y-%m-%d_%H-%M-%S", gmtime(&t)); }
}

static int cmpStr(const void *a, const void *b) { return strcmp(*(char *const *)a, *(char *const *)b); }
static void removeTree(const char *path) {
    DIR *d = opendir(path);
    if (d) {
        struct dirent *de;
        while ((de = readdir(d))) {
            if (!strcmp(de->d_name, ".") || !strcmp(de->d_name, "..")) continue;
            char p[900]; snprintf(p, sizeof p, "%s/%s", path, de->d_name);
            struct stat st; if (stat(p, &st) == 0 && S_ISDIR(st.st_mode)) removeTree(p); else remove(p);
        }
        closedir(d);
    }
    rmdir(path);
}
// Our own backup folders start with "YYYY-MM-DD_HH-MM-SS "; anything else in there belongs to the user and is left alone.
static bool isBackupName(const char *n) {
    static const char pat[] = "0000-00-00_00-00-00 ";
    for (int i = 0; pat[i]; i++) if (pat[i] == '0' ? (n[i] < '0' || n[i] > '9') : n[i] != pat[i]) return false;
    return n[sizeof pat - 1] != 0;
}
static void pruneBackups(const char *keep) {  // keep the newest KEEP_BACKUPS, and always the one just made (the clock may be wrong)
    DIR *d = opendir(BACKUP_ROOT); if (!d) return;
    char *names[512]; int n = 0; struct dirent *de;
    while ((de = readdir(d)) && n < 512) if (isBackupName(de->d_name)) names[n++] = strdup(de->d_name);
    closedir(d);
    qsort(names, n, sizeof *names, cmpStr);
    int extra = n - KEEP_BACKUPS;
    for (int i = 0; i < n; i++) {
        char p[700]; snprintf(p, sizeof p, "%s/%s", BACKUP_ROOT, names[i]);
        if (extra > 0 && strcmp(p, keep)) { removeTree(p); extra--; }
        free(names[i]);
    }
}
// Writes a copy to the SD card and checks it. A copy that could not be completed is removed again, and older ones are kept.
static bool backupArchive(const u8 *ar, size_t len, const char *tag, char *outDir, size_t outLen) {
    Entry *e; int n = archiveParse(ar, len, &e); if (n < 0) return false;
    char ts[40]; localStamp(ts, sizeof ts);
    snprintf(outDir, outLen, "%s/%s %s %s", BACKUP_ROOT, ts, g_users[g_user].safe, tag);
    struct stat st; bool existed = stat(outDir, &st) == 0, ok = true;
    for (int i = 0; i < n && ok; i++) {
        char p[900]; snprintf(p, sizeof p, "%s/%s", outDir, e[i].name);
        if (!writeFile(p, e[i].data, e[i].size)) ok = false;
        else { Buf chk = {0}; if (!readFile(p, &chk) || chk.len != e[i].size || memcmp(chk.p, e[i].data, chk.len)) ok = false; bufFree(&chk); }
    }
    free(e);
    if (ok) pruneBackups(outDir); else if (!existed) removeTree(outDir);
    return ok;
}

// Where a key's value starts. Looks at the player's own data first (depth 2, i.e. {"playerData":{ here }}), because
// the same names also appear in nested records (e.g. a second "ShellShards" with another number).
static const char *jsonFind(const char *s, const char *key) {
    int depth = 0; bool str = false; size_t kl = strlen(key);
    for (const char *p = s; *p; p++) {
        if (str) { if (*p == '\\' && p[1]) p++; else if (*p == '"') str = false; continue; }
        if (*p == '"') { if (depth == 2 && !strncmp(p, key, kl)) return p + kl; str = true; }
        else if (*p == '{' || *p == '[') depth++; else if (*p == '}' || *p == ']') depth--;
    }
    const char *q = strstr(s, key); return q ? q + kl : NULL;
}
static double jsonNum(const char *s, const char *key) { const char *q = jsonFind(s, key); return q ? atof(q) : 0; }
static void jsonStr(const char *s, const char *key, char *out, size_t n) {
    out[0] = 0; const char *q = jsonFind(s, key); if (!q) return;
    size_t i = 0; while (*q && *q != '"' && i < n - 1) out[i++] = *q++;
    out[i] = 0;
}
static void slotFromJson(const u8 *d, size_t n, Slot *out) {
    char *s = malloc(n + 1); memcpy(s, d, n); s[n] = 0;
    out->have = true; out->pct = jsonNum(s, "\"completionPercentage\":");
    out->hash = fnv64(d, n);
    out->masks = (int)jsonNum(s, "\"maxHealth\":"); out->rosaries = (int)jsonNum(s, "\"geo\":"); out->shards = (int)jsonNum(s, "\"ShellShards\":");
    out->hours = jsonNum(s, "\"playTime\":") / 3600.0; jsonStr(s, "\"version\":\"", out->ver, sizeof out->ver);
    char scene[64], code[40]; jsonStr(s, "\"respawnScene\":\"", scene, sizeof scene); jsonStr(s, "\"currentArea\":\"", code, sizeof code);
    areaName(scene, code, out->area, sizeof out->area);
    free(s);
}
static int slotOfName(const char *name) {  // "userN.dat" -> N (1..4), else 0
    int slot = 0; char want[16];
    if (sscanf(name, "user%d.dat", &slot) != 1 || slot < 1 || slot > 4) return 0;
    snprintf(want, sizeof want, "user%d.dat", slot); return strcmp(name, want) ? 0 : slot;
}
static void readSwitchSummary(void) {
    memset(g_sw, 0, sizeof g_sw); g_swRead = false;
    Buf ar = {0};
    if (R_SUCCEEDED(mountSave()) && packSave(&ar)) {
        g_swRead = true;
        Entry *e; int n = archiveParse(ar.p, ar.len, &e);
        for (int i = 0; i < n; i++) { int slot = slotOfName(e[i].name); if (slot) slotFromJson(e[i].data, e[i].size, &g_sw[slot]); }
        if (n >= 0) free(e);
    }
    unmountSave(); bufFree(&ar);
}

static bool silksongRunning(void) {
    u64 pid = 0, tid = 0;
    if (R_FAILED(pmdmntGetApplicationProcessId(&pid))) return false;
    if (R_FAILED(pminfoGetProgramId(&tid, pid))) return true;
    return tid == SILKSONG_TID;
}

// ================================================================ network
static void netInfo(void) {
    u32 gw, d1, d2;
    if (R_FAILED(nifmGetCurrentIpConfigInfo(&g_myIp, &g_mask, &gw, &d1, &d2))) g_myIp = g_mask = 0;
}
static bool sendAll(int s, const u8 *p, size_t n) {
    while (n) { ssize_t w = send(s, p, n > 65536 ? 65536 : n, 0); if (w <= 0) return false; p += w; n -= w; }
    return true;
}
static bool recvAll(int s, u8 *p, size_t n) {
    while (n) { ssize_t r = recv(s, p, n, 0); if (r <= 0) return false; p += r; n -= r; }
    return true;
}
// Connect with a timeout (ms); returns a blocking socket or -1.
static int connectTo(struct in_addr a, int ms) {
    int s = socket(AF_INET, SOCK_STREAM, 0); if (s < 0) return -1;
    int fl = fcntl(s, F_GETFL, 0); fcntl(s, F_SETFL, fl | O_NONBLOCK);
    struct sockaddr_in sa = {0}; sa.sin_family = AF_INET; sa.sin_port = htons(PORT); sa.sin_addr = a;
    if (connect(s, (struct sockaddr *)&sa, sizeof sa) != 0 && errno != EINPROGRESS) { close(s); return -1; }
    struct pollfd pf = { s, POLLOUT, 0 };
    int err = 0; socklen_t el = sizeof err;
    if (poll(&pf, 1, ms) != 1 || getsockopt(s, SOL_SOCKET, SO_ERROR, &err, &el) != 0 || err != 0) { close(s); return -1; }
    fcntl(s, F_SETFL, fl);
    struct timeval tv = { 150, 0 };
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof tv); setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv);
    return s;
}
static bool requestTo(struct in_addr a, int connectMs, u32 cmd, const u8 *payload, size_t len, u32 *status, Buf *out) {
    int s = connectTo(a, connectMs); if (s < 0) return false;
    if (cmd == CMD_HELLO) { struct timeval tv = { 12, 0 }; setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof tv); }   // answered at once, unless the PC is busy
    u32 hdr[3] = { MAGIC, cmd, (u32)len };
    bool ok = sendAll(s, (u8 *)hdr, 12) && (len == 0 || sendAll(s, payload, len));
    u32 rh[3];
    if (ok) ok = recvAll(s, (u8 *)rh, 12) && rh[0] == MAGIC && rh[2] < 64 * 1024 * 1024;
    if (ok) { out->len = 0; bufReserve(out, rh[2] + 1); ok = recvAll(s, out->p, rh[2]); out->len = rh[2]; out->p[out->len] = 0; *status = rh[1]; }
    close(s); return ok;
}
static bool request(u32 cmd, const u8 *payload, size_t len, u32 *status, Buf *out) {
    return requestTo(g_pc, 3000, cmd, payload, len, status, out);
}

// HELLO reply: lines "name=", "slot=n|pct|hours|version|when|area|hash|masks|rosaries|shards", "warn=".
static void parseHello(const char *t) {
    memset(g_pcSlots, 0, sizeof g_pcSlots); g_pcWarn[0] = 0; char name[96] = "";
    char *copy = strdup(t), *sp = NULL;
    for (char *ln = strtok_r(copy, "\n", &sp); ln; ln = strtok_r(NULL, "\n", &sp)) {
        if (!strncmp(ln, "name=", 5)) snprintf(name, sizeof name, "%s", ln + 5);
        else if (!strncmp(ln, "warn=", 5)) snprintf(g_pcWarn, sizeof g_pcWarn, "%s", ln + 5);
        else if (!strncmp(ln, "slot=", 5)) {
            int n = atoi(ln + 5); if (n < 1 || n > 4) continue;
            Slot *s = &g_pcSlots[n]; s->have = true;
            char *f[10] = {0}; int k = 0; char *q = ln + 5, *x;
            while (k < 10 && (x = strsep(&q, "|"))) f[k++] = x;
            if (k >= 5) { s->pct = atof(f[1]); s->hours = atof(f[2]); snprintf(s->ver, sizeof s->ver, "%s", f[3]); snprintf(s->when, sizeof s->when, "%s", f[4]); }
            if (k >= 6) snprintf(s->area, sizeof s->area, "%s", f[5]);
            s->hash = k >= 7 ? strtoull(f[6], NULL, 16) : 0;
            if (k >= 10) { s->masks = atoi(f[7]); s->rosaries = atoi(f[8]); s->shards = atoi(f[9]); }
        }
    }
    free(copy);
    snprintf(g_pcName, sizeof g_pcName, "%.60s  \xC2\xB7  %s", name[0] ? name : "PC", inet_ntoa(g_pc));
}
static bool helloAt(struct in_addr a, int ms) {
    Buf r = {0}; u32 st = 1;
    bool ok = requestTo(a, ms, CMD_HELLO, NULL, 0, &st, &r) && st == 0;
    if (ok) { g_pc = a; g_havePc = true; parseHello((char *)r.p); }
    bufFree(&r); return ok;
}
static void rememberPc(void) {
    char ip[32]; snprintf(ip, sizeof ip, "%s\n", inet_ntoa(g_pc));
    writeFile(CONFIG_PATH, (const u8 *)ip, strlen(ip));
}
static bool savedPc(struct in_addr *a) {
    Buf b = {0}; bool ok = false;
    if (readFile(CONFIG_PATH, &b) && b.len > 6 && b.len < 32) {
        char ip[32] = {0}; memcpy(ip, b.p, b.len);
        for (char *c = ip; *c; c++) if (*c == '\n' || *c == '\r' || *c == ' ') *c = 0;
        ok = inet_aton(ip, a) != 0;
    }
    bufFree(&b); return ok;
}

// Find the PC: 1) broadcast, 2) the last PC used, 3) every address on this subnet.
static bool findPc(void) {
    netInfo(); g_havePc = false; memset(g_pcSlots, 0, sizeof g_pcSlots); g_pcWarn[0] = 0;
    if (!g_myIp) return false;
    int s = socket(AF_INET, SOCK_DGRAM, 0);
    if (s >= 0) {
        int yes = 1; setsockopt(s, SOL_SOCKET, SO_BROADCAST, &yes, sizeof yes);
        struct timeval tv = { 0, 600000 }; setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof tv);
        u32 targets[2] = { htonl(INADDR_BROADCAST), g_mask ? (g_myIp | ~g_mask) : htonl(INADDR_BROADCAST) };
        for (int tries = 0; tries < 3 && !g_havePc; tries++) {
            for (int t = 0; t < 2; t++) {
                struct sockaddr_in to = {0}; to.sin_family = AF_INET; to.sin_port = htons(PORT); to.sin_addr.s_addr = targets[t];
                sendto(s, "SKSY?", 5, 0, (struct sockaddr *)&to, sizeof to);
            }
            char buf[160]; struct sockaddr_in from; socklen_t fl = sizeof from;
            int n = recvfrom(s, buf, sizeof buf - 1, 0, (struct sockaddr *)&from, &fl);
            if (n >= 5 && !memcmp(buf, "SKSY!", 5)) helloAt(from.sin_addr, 3000);
        }
        close(s);
    }
    struct in_addr a;
    if (!g_havePc && savedPc(&a)) helloAt(a, 2000);
    if (!g_havePc && g_mask) {
        u32 net = ntohl(g_myIp & g_mask), hosts = ~ntohl(g_mask);
        if (hosts > 1 && hosts <= 255) {
            overlay("SEARCHING", "No answer to the broadcast. Trying each address on your network...", DLG_WAIT);
            for (u32 base = 1; base < hosts && !g_havePc; base += 16) {
                int fds[16]; u32 ips[16]; int cnt = 0;
                for (u32 h = base; h < base + 16 && h < hosts; h++) {
                    u32 ip = htonl(net | h); if (ip == g_myIp) continue;
                    int fd = socket(AF_INET, SOCK_STREAM, 0); if (fd < 0) continue;
                    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
                    struct sockaddr_in sa = {0}; sa.sin_family = AF_INET; sa.sin_port = htons(PORT); sa.sin_addr.s_addr = ip;
                    connect(fd, (struct sockaddr *)&sa, sizeof sa);
                    fds[cnt] = fd; ips[cnt] = ip; cnt++;
                }
                struct pollfd pf[16];
                for (int i = 0; i < cnt; i++) { pf[i].fd = fds[i]; pf[i].events = POLLOUT; pf[i].revents = 0; }
                if (cnt) poll(pf, cnt, 400);
                u32 hit = 0;
                for (int i = 0; i < cnt; i++) {
                    int err = 0; socklen_t el = sizeof err;
                    if (!hit && (pf[i].revents & POLLOUT) && getsockopt(fds[i], SOL_SOCKET, SO_ERROR, &err, &el) == 0 && err == 0) hit = ips[i];
                    close(fds[i]);
                }
                if (hit) helloAt((struct in_addr){ hit }, 2000);
            }
        }
    }
    if (g_havePc) rememberPc();
    return g_havePc;
}
static bool refreshPc(void) {  // re-ask the known PC, else search again
    if (g_havePc && helloAt(g_pc, 2000)) return true;
    return findPc();
}

static void askPcIp(void) {
    SwkbdConfig kbd; char out[32] = {0};
    if (R_FAILED(swkbdCreate(&kbd, 0))) return;
    swkbdConfigMakePresetDefault(&kbd);
    swkbdConfigSetType(&kbd, SwkbdType_NumPad);
    swkbdConfigSetLeftOptionalSymbolKey(&kbd, ".");
    swkbdConfigSetStringLenMax(&kbd, 15);
    swkbdConfigSetHeaderText(&kbd, "PC address (shown in the SilkSync window on the PC)");
    struct in_addr a;
    if (savedPc(&a)) swkbdConfigSetInitialText(&kbd, inet_ntoa(a));
    Result rc = swkbdShow(&kbd, out, sizeof out);
    swkbdClose(&kbd);
    if (R_FAILED(rc) || !out[0]) return;
    if (!inet_aton(out, &a)) { setStatus(true, "'%s' is not an IP address.", out); return; }
    overlay("CONNECTING", "Asking the PC at that address...", DLG_WAIT);
    netInfo();
    if (helloAt(a, 4000)) { rememberPc(); setStatus(false, "Connected to the PC."); }
    else setStatus(true, "No answer from %s. Check that SilkSync is open on the PC and both are on the same network.", out);
}

// ================================================================ actions
static void confirmText(char *o, size_t n, const Slot *src, const char *sName, const Slot *dst, const char *dName) {
    int l = 0; o[0] = 0; bool warn = false;
    for (int s = 1; s <= 4 && l < (int)n; s++) {
        if (!src[s].have) continue;
        char sa[48] = "", da[48] = "";
        if (src[s].area[0]) snprintf(sa, sizeof sa, ", %s", src[s].area);
        if (dst[s].area[0]) snprintf(da, sizeof da, ", %s", dst[s].area);
        char sp[32], dp[32]; fmtPlay(src[s].hours, sp, sizeof sp); fmtPlay(dst[s].hours, dp, sizeof dp);
        if (dst[s].have && sameSave(&src[s], &dst[s]))
            l += snprintf(o + l, n - l, "Slot %d: the %s and the %s already have the same save (%.0f%%, %s%s).\n", s, sName, dName, src[s].pct, sp, sa);
        else if (dst[s].have)
            l += snprintf(o + l, n - l, "Slot %d: the %s's %.0f%% (%s%s) replaces the %s's %.0f%% (%s%s).\n", s, sName, src[s].pct, sp, sa, dName, dst[s].pct, dp, da);
        else
            l += snprintf(o + l, n - l, "Slot %d: the %s's %.0f%% (%s%s) is copied to the %s.\n", s, sName, src[s].pct, sp, sa, dName);
        if (dst[s].have && !sameSave(&src[s], &dst[s]) && secsOf(dst[s].hours) > secsOf(src[s].hours)) warn = true;
    }
    if (warn && l < (int)n) l += snprintf(o + l, n - l, "Careful: the %s has MORE play time on a slot above.\n", dName);
    if (l < (int)n) snprintf(o + l, n - l, "The %s save is backed up first.", dName);
}

static void doPush(void) {
    if (silksongRunning()) { setStatus(true, "Close Silksong on the Switch first (Home, then X), so the save is complete."); return; }
    overlay("SENDING", "Reading the Switch save...", DLG_WAIT);
    Buf ar = {0};
    bool ok = R_SUCCEEDED(mountSave()) && packSave(&ar);
    unmountSave();
    if (!ok) { setStatus(true, "Could not read the Switch save."); bufFree(&ar); return; }
    char dir[600];
    bool copied = backupArchive(ar.p, ar.len, "sent to PC", dir, sizeof dir);   // a copy of exactly what was sent
    overlay("SENDING", "Sending to the PC and applying it there. This can take about 20 seconds while Steam updates achievements...", DLG_WAIT);
    Buf r = {0}; u32 st = 1;
    if (!request(CMD_PUSH, ar.p, ar.len, &st, &r)) setStatus(true, "Lost the connection to the PC. Check the SilkSync window on the PC.");
    else setStatus(st != 0, "%s%s%s", st == 0 ? "" : "The PC refused: ", (char *)r.p, copied ? "" : "\nNo copy was kept on the SD card. It may be full.");
    bufFree(&ar); bufFree(&r);
}

static int writeEntries(Entry *e, int n, char *msg, size_t msgLen, int *failed) {
    int written = 0; *failed = 0;
    for (int i = 0; i < n; i++) {
        char path[300];
        if (!strcmp(e[i].name, "__message__")) { snprintf(msg, msgLen, "%.*s", (int)(e[i].size < msgLen - 1 ? e[i].size : msgLen - 1), (const char *)e[i].data); continue; }
        if (!strcmp(e[i].name, "__delete__")) {   // comes after the files
            if (*failed) continue;
            char *list = strndup((const char *)e[i].data, e[i].size), *sp = NULL;
            for (char *ln = strtok_r(list, "\n", &sp); ln; ln = strtok_r(NULL, "\n", &sp)) {
                if (strstr(ln, "..") || ln[0] == '/') continue;
                snprintf(path, sizeof path, "save:/%s", ln); remove(path); fsdevCommitDevice("save");
            }
            free(list); continue;
        }
        snprintf(path, sizeof path, "save:/%s", e[i].name);
        bool ok = writeFile(path, e[i].data, e[i].size) && R_SUCCEEDED(fsdevCommitDevice("save"));
        if (ok) { Buf chk = {0}; ok = readFile(path, &chk) && chk.len == e[i].size && !memcmp(chk.p, e[i].data, chk.len); bufFree(&chk); }
        if (ok) written++; else (*failed)++;
    }
    return written;
}
// Undoes a failed import: removes the files the original save did not have, then writes the original ones back.
static int putBack(Entry *e, int n, const Buf *ar) {
    Entry *orig; int on = archiveParse(ar->p, ar->len, &orig), bad = 0; char dummy[8];
    if (on < 0) return 1;
    for (int i = 0; i < n; i++) {
        if (!strncmp(e[i].name, "__", 2)) continue;
        bool had = false; for (int j = 0; j < on && !had; j++) had = !strcmp(orig[j].name, e[i].name);
        if (had) continue;
        char p[300]; snprintf(p, sizeof p, "save:/%s", e[i].name); remove(p);
        char *dir = strrchr(p, '/'); if (dir > p + 5) { *dir = 0; rmdir(p); }   // its folder too, if that is empty now
    }
    fsdevCommitDevice("save");
    writeEntries(orig, on, dummy, sizeof dummy, &bad); free(orig); return bad;
}

// Builds what to apply from a backup folder on the SD card: its slots and their restore points replace the
// current ones (shared.dat is left alone, so no achievements are lost).
static bool buildFromSdBackup(const Buf *snap, const Buf *cur, const char *when, Buf *out) {
    Entry *se, *ce; int sn = archiveParse(snap->p, snap->len, &se); if (sn < 0) return false;
    int cn = archiveParse(cur->p, cur->len, &ce); if (cn < 0) { free(se); return false; }
    bool slots[5] = {0}; u32 count = 0;
    for (int i = 0; i < sn; i++) { int k = slotOfName(se[i].name); if (k) slots[k] = true; }
    out->len = 0; bufU32(out, 0);
    for (int i = 0; i < sn; i++) {
        int rp = 0; bool take = slotOfName(se[i].name) || (sscanf(se[i].name, "Restore_Points%d/", &rp) == 1 && rp >= 1 && rp <= 4 && slots[rp]);
        if (!take) continue;
        u16 nl = strlen(se[i].name); bufU16(out, nl); bufPut(out, se[i].name, nl); bufU32(out, se[i].size); bufPut(out, se[i].data, se[i].size); count++;
    }
    Buf del = {0};
    for (int i = 0; i < cn; i++) {
        int rp = 0; if (sscanf(ce[i].name, "Restore_Points%d/", &rp) != 1 || rp < 1 || rp > 4 || !slots[rp]) continue;
        bool keep = false; for (int j = 0; j < sn && !keep; j++) keep = !strcmp(se[j].name, ce[i].name);
        if (!keep) { if (del.len) bufPut(&del, "\n", 1); bufPut(&del, ce[i].name, strlen(ce[i].name)); }
    }
    if (del.len) { bufU16(out, 10); bufPut(out, "__delete__", 10); bufU32(out, del.len); bufPut(out, del.p, del.len); count++; }
    char msg[200]; int ml = snprintf(msg, sizeof msg, "Restored the Switch backup from %s.", when);
    bufU16(out, 11); bufPut(out, "__message__", 11); bufU32(out, ml); bufPut(out, msg, ml); count++;
    memcpy(out->p, &count, 4);
    bufFree(&del); free(se); free(ce);
    return slots[1] || slots[2] || slots[3] || slots[4];
}

typedef enum { SRC_PC, SRC_PC_BACKUP, SRC_SD_BACKUP } Source;
// Replaces this Switch's save: from the PC's save, a PC backup (id), or an SD backup folder (path).
static void receive(Source src, const char *ref, const char *when) {
    if (silksongRunning()) { setStatus(true, "Close Silksong on the Switch first (Home, then X), then try again."); return; }
    overlay("RECEIVING", "Backing up the Switch save to the SD card...", DLG_WAIT);
    Buf ar = {0}, r = {0}, snap = {0};
    Entry *e = NULL; int n = -1;
    char dir[600] = "";
    if (src == SRC_SD_BACKUP && !packFolder(ref, &snap)) { setStatus(true, "Could not read that backup. Nothing was changed."); goto done; }  // read it before pruning can remove it
    if (R_FAILED(mountSave()) || !packSave(&ar)) { setStatus(true, "Could not read the Switch save. Nothing was changed."); goto done; }
    if (!backupArchive(ar.p, ar.len, src == SRC_PC ? "before PC import" : "before restoring a backup", dir, sizeof dir)) {
        setStatus(true, "Could not back up the Switch save to the SD card. Nothing was changed."); goto done;
    }
    if (src == SRC_SD_BACKUP) {
        if (!buildFromSdBackup(&snap, &ar, when, &r)) { setStatus(true, "That backup has no save slots. Nothing was changed."); goto done; }
    } else {
        overlay("RECEIVING", src == SRC_PC ? "Asking the PC for its save..." : "Asking the PC for that backup...", DLG_WAIT);
        u32 st = 1; bool ok;
        if (src == SRC_PC) ok = request(CMD_PULL, ar.p, ar.len, &st, &r);
        else {
            Buf pl = {0}; u16 il = strlen(ref); bufU16(&pl, il); bufPut(&pl, ref, il); bufPut(&pl, ar.p, ar.len);
            ok = request(CMD_PULL_BACKUP, pl.p, pl.len, &st, &r); bufFree(&pl);
        }
        if (!ok) { setStatus(true, "Lost the connection to the PC. Nothing was changed."); goto done; }
        if (st != 0) { setStatus(true, "The PC refused: %s", (char *)r.p); goto done; }
    }
    n = archiveParse(r.p, r.len, &e);
    if (n <= 0) { setStatus(true, "Got something unreadable. Nothing was changed."); goto done; }
    overlay("RECEIVING", "Writing the save and checking every file...", DLG_WAIT);
    char msg[1200] = ""; int failed;
    appletLockExit();   // closing the app now waits until the save is complete
    int written = writeEntries(e, n, msg, sizeof msg, &failed);
    int f2 = failed ? putBack(e, n, &ar) : 0;
    appletUnlockExit();
    if (failed) {
        setStatus(true, "%d file(s) could not be written, so the original save was put back%s. Backup: %s",
                  failed, f2 ? " (only partly!)" : "", dir + 5);
    } else setStatus(false, "Done: %d files written and checked.\n%s", written, msg);
done:
    if (n >= 0) free(e);
    unmountSave(); bufFree(&ar); bufFree(&r); bufFree(&snap);
    readSwitchSummary();
}
static void doPull(void) { receive(SRC_PC, NULL, NULL); }

// ================================================================ backups screen
typedef struct { bool onPc, pcSave; char id[256], when[24], label[128], who[40]; Slot slots[5]; } Snap;   // label = what this copy is; who = profile (several users only)
static Snap *g_snaps = NULL; static int g_snapCount = 0, g_snapCap = 0;
static int cmpSnap(const void *a, const void *b) { return strcmp(((const Snap *)b)->when, ((const Snap *)a)->when); }  // newest first
static Snap *addSnap(void) {
    if (g_snapCount == g_snapCap) { g_snapCap = g_snapCap ? g_snapCap * 2 : 32; g_snaps = realloc(g_snaps, g_snapCap * sizeof(Snap)); }
    Snap *s = &g_snaps[g_snapCount++]; memset(s, 0, sizeof *s); return s;
}
static int sdBackupFolders(char names[][256], int max) {
    DIR *d = opendir(BACKUP_ROOT); if (!d) return 0;
    int n = 0; struct dirent *de;
    while ((de = readdir(d)) && n < max) if (isBackupName(de->d_name)) snprintf(names[n++], 256, "%s", de->d_name);
    closedir(d); return n;
}
static bool g_pcListOk = false;
static void loadSnaps(void) {
    g_snapCount = 0;
    static char names[256][256]; int n = sdBackupFolders(names, 256);
    for (int i = 0; i < n; i++) {   // "YYYY-MM-DD_HH-MM-SS <nick> <what>"
        const char *nm = names[i];
        Snap *s = addSnap(); s->onPc = false; s->pcSave = false;
        snprintf(s->id, sizeof s->id, "%s/%s", BACKUP_ROOT, nm);
        snprintf(s->when, sizeof s->when, "%.10s %.2s:%.2s", nm, nm + 11, nm + 14);
        const char *tag = nm + 20, *what = tag; int nl = (int)strcspn(tag, " ");   // "<nick> <what>" (a nick can have spaces)
        static const char *const kinds[][2] = { { "before PC import", "Taken just before the PC's save replaced it" },
                                                { "sent to PC", "The save that was sent to the PC" },
                                                { "before restoring a backup", "Taken just before a backup was restored" } };
        for (int k = 0; k < 3; k++) {
            size_t tl = strlen(tag), kl = strlen(kinds[k][0]);
            if (tl >= kl && !strcmp(tag + tl - kl, kinds[k][0])) { what = kinds[k][1]; nl = (int)(tl - kl) - 1; break; }
        }
        snprintf(s->label, sizeof s->label, "%s", what);
        if (g_userCount > 1 && nl > 0) { snprintf(s->who, sizeof s->who, "%.*s", nl < 39 ? nl : 39, tag); }
        bool any = false;
        for (int k = 1; k <= 4; k++) {
            char p[600]; snprintf(p, sizeof p, "%s/user%d.dat", s->id, k);
            Buf b = {0}; if (readFile(p, &b) && b.len) { slotFromJson(b.p, b.len, &s->slots[k]); any = true; } bufFree(&b);
        }
        if (!any) g_snapCount--;
    }
    g_pcListOk = false;
    Buf r = {0}; u32 st = 1;
    if (g_havePc && request(CMD_LIST_BACKUPS, NULL, 0, &st, &r) && st == 0) {
        g_pcListOk = true;
        char *sp = NULL;
        for (char *ln = strtok_r((char *)r.p, "\n", &sp); ln; ln = strtok_r(NULL, "\n", &sp)) {
            char *f[5] = {0}; int k = 0; char *q = ln, *x;
            while (k < 5 && (x = strsep(&q, "\t"))) f[k++] = x;
            if (k < 5 || strcmp(f[2], "pc")) continue;   // the Switch's own copies are already on the SD card
            Snap *s = addSnap(); s->onPc = true; s->pcSave = true;
            snprintf(s->id, sizeof s->id, "%s", f[0]); snprintf(s->when, sizeof s->when, "%s", f[1]);
            snprintf(s->label, sizeof s->label, "%s", f[3]);
            char *sp2 = NULL;
            for (char *sl = strtok_r(f[4], ";", &sp2); sl; sl = strtok_r(NULL, ";", &sp2)) {
                char *g[9] = {0}; int m = 0; char *qq = sl, *y;
                while (m < 9 && (y = strsep(&qq, "|"))) g[m++] = y;
                int slot = atoi(g[0]); if (m < 4 || slot < 1 || slot > 4) continue;
                s->slots[slot].have = true; s->slots[slot].pct = atof(g[1]); s->slots[slot].hours = atof(g[2]);
                snprintf(s->slots[slot].ver, sizeof s->slots[slot].ver, "%s", g[3]);
                if (m >= 5) snprintf(s->slots[slot].area, sizeof s->slots[slot].area, "%s", g[4]);
                s->slots[slot].hash = m >= 6 ? strtoull(g[5], NULL, 16) : 0;
                if (m >= 9) { s->slots[slot].masks = atoi(g[6]); s->slots[slot].rosaries = atoi(g[7]); s->slots[slot].shards = atoi(g[8]); }
            }
        }
    }
    bufFree(&r);
    qsort(g_snaps, g_snapCount, sizeof(Snap), cmpSnap);
}

// The slot of a backup that its row shows: the first one that differs from the saves now, so that "Same as ..." is
// only said when every slot is the same. Otherwise the first slot.
static int snapSlot(const Snap *s) {
    int first = 0;
    for (int k = 1; k <= 4; k++) {
        if (!s->slots[k].have) continue;
        if (!first) first = k;
        bool sw = g_sw[k].have, pc = g_havePc && g_pcSlots[k].have;
        if ((!sw && !pc) || (sw && !sameSave(&s->slots[k], &g_sw[k])) || (pc && !sameSave(&s->slots[k], &g_pcSlots[k]))) return k;
    }
    return first;
}

#define ROWS 6
static void drawBackups(int sel, int top) {
    gfxBegin();
    drawLogo(48, 28);
    drawText(F_TITLE, 178, 40, C_BONE, "BACKUPS");
    drawText(F_BODY, 182, 104, C_DIM, g_havePc ? (g_pcListOk ? "Put any saved copy back on the Switch or the PC. Whatever it replaces is backed up first."
                                                              : "Saved copies on this Switch. (Could not get the PC's list.)")
                                               : "Saved copies on this Switch. Connect to the PC to see its backups too.");
    fillRect(56, 160, SCR_W - 112, 1, COL(196, 40, 58, 160)); fillCircle(SCR_W / 2, 160.5f, 4, C_CRIMSON);
    if (g_snapCount == 0) drawText(F_BODY, 80, 200, C_DIM, "No backups yet. One is made automatically before every sync.");
    else {
        char pos[32]; snprintf(pos, sizeof pos, "%d of %d", sel + 1, g_snapCount);
        drawText(F_SMALL, SCR_W - 56 - textWidth(F_SMALL, pos), 58, C_DIM, pos);
    }
    for (int i = top; i < g_snapCount && i < top + ROWS; i++) {
        Snap *s = &g_snaps[i]; int y = 176 + (i - top) * 77, x = 56, w = SCR_W - 112;
        bool on = i == sel;
        fillRound(x, y, w, 70, 14, on ? COL(70, 18, 28, 235) : COL(16, 6, 9, 190));
        if (on) strokeRound(x, y, w, 70, 14, COL(196, 40, 58, 230));
        // where it came from
        const char *chip = s->pcSave ? "PC SAVE" : "SWITCH SAVE"; int cw = textWidth(F_SMALL, chip);
        fillRound(x + 20, y + 21, cw + 24, 28, 14, s->pcSave ? C_CRIMSON : COL(90, 80, 70, 255));
        drawText(F_SMALL, x + 32, y + 22, C_BONE, chip);
        // when + where, and what this copy is
        int sl = snapSlot(s);
        Slot *b = &s->slots[sl];
        char head[140]; snprintf(head, sizeof head, "%s%s%s%s%s", s->when, b->area[0] ? "  \xC2\xB7  " : "", b->area, s->who[0] ? "  \xC2\xB7  " : "", s->who);
        drawText(F_BOLD, x + 190, y + 8, C_BONE, head);
        int statW = drawStats(x + 190, y + 40, b, true);
        // progress, and how it compares with the saves now
        char rest[40] = ""; int rl = 0, more = 0;
        for (int k = 1; k <= 4; k++) if (k != sl && s->slots[k].have) rl += snprintf(rest + rl, sizeof rest - rl, "%s%d", more++ ? ", " : "", k);
        char pt[32]; fmtPlay(b->hours, pt, sizeof pt);
        char sum[96]; int l0 = snprintf(sum, sizeof sum, "Slot %d:  %.0f%%  \xC2\xB7  %s", sl, b->pct, pt);
        if (more) snprintf(sum + l0, sizeof sum - l0, "  (+ slot%s %s)", more > 1 ? "s" : "", rest);
        if (more && 190 + textWidth(F_BOLD, head) + 24 + textWidth(F_BODY, sum) > w - 24) snprintf(sum + l0, sizeof sum - l0, "  (+%d)", more);   // long name
        drawText(F_BODY, x + w - 24 - textWidth(F_BODY, sum), y + 6, C_BONE, sum);
        char cmp[160]; bool newer;
        const Slot *csw = g_sw[sl].have ? &g_sw[sl] : NULL, *cpc = g_havePc && g_pcSlots[sl].have ? &g_pcSlots[sl] : NULL;
        compareText(b, csw, cpc, cmp, sizeof cmp, &newer, false);
        if (!cmp[0]) snprintf(cmp, sizeof cmp, "Slot %d is empty now", sl);
        if (190 + statW + 40 + textWidth(F_SMALL, cmp) > w - 24) compareText(b, csw, cpc, cmp, sizeof cmp, &newer, true);
        drawText(F_SMALL, x + w - 24 - textWidth(F_SMALL, cmp), y + 40, newer ? COL(150, 225, 160, 255) : C_DIM, cmp);
    }
    if (top > 0) drawText(F_SMALL, SCR_W / 2 - 6, 162, C_DIM, "\xE2\x80\xA6");
    const char *l[4], *t[4]; int n = 0;
    if (g_snapCount) { l[n] = "A"; t[n++] = "Put on Switch"; l[n] = "Y"; t[n++] = "Put on PC"; }
    l[n] = "X"; t[n++] = "Delete Switch backups";
    l[n] = "B"; t[n++] = "Back";
    drawHintBar(l, t, n);
}

static void clearSdBackups(void) {
    static char names[256][256]; int n = sdBackupFolders(names, 256);
    if (n == 0) { overlay("NOTHING TO DELETE", "There are no backups on this Switch.", DLG_OK); waitButtons(HidNpadButton_A | HidNpadButton_B | HidNpadButton_Plus); return; }
    char body[400];
    snprintf(body, sizeof body, "This permanently deletes all %d backup folder(s) in sd:/switch/SilkSync/backups, including the copies made before each sync. "
             "There is no recycle bin on the Switch, so this can't be undone.\nThe PC's backups are not touched.", n);
    overlay("DELETE ALL SWITCH BACKUPS?", body, DLG_CONFIRM);
    if (!confirmed()) return;
    overlay("DELETING", "Deleting the Switch backups...", DLG_WAIT);
    for (int i = 0; i < n; i++) { char p[600]; snprintf(p, sizeof p, "%s/%.255s", BACKUP_ROOT, names[i]); removeTree(p); }
    int left = sdBackupFolders(names, 256);
    snprintf(body, sizeof body, left ? "%d backup folder(s) could not be deleted." : "Deleted %d Switch backup folder(s).", left ? left : n);
    overlay(left ? "SOME BACKUPS ARE LEFT" : "BACKUPS DELETED", body, DLG_OK);
    waitButtons(HidNpadButton_A | HidNpadButton_B | HidNpadButton_Plus);
}

// Returns true when something was restored (the main screen then shows the result).
static bool restoreSnap(const Snap *s, bool toSwitch) {
    if (!toSwitch || s->onPc) {
        if (!g_havePc || !refreshPc()) { setStatus(true, "The PC is not answering. Open SilkSync on the PC, then try again."); return true; }
    }
    char body[1400]; confirmText(body, sizeof body, s->slots, "backup", toSwitch ? g_sw : g_pcSlots, toSwitch ? "Switch" : "PC");
    overlay(toSwitch ? "PUT THIS BACKUP ON THE SWITCH?" : "PUT THIS BACKUP ON THE PC?", body, DLG_CONFIRM);
    if (!confirmed()) return false;
    if (toSwitch) { receive(s->onPc ? SRC_PC_BACKUP : SRC_SD_BACKUP, s->id, s->when); return true; }
    Buf r = {0}; u32 st = 1; bool ok;
    if (s->onPc) {
        overlay("RESTORING", "Asking the PC to restore that backup...", DLG_WAIT);
        ok = request(CMD_RESTORE_PC, (const u8 *)s->id, strlen(s->id), &st, &r);
    } else {
        overlay("RESTORING", "Sending the backup to the PC. Steam may take a few seconds...", DLG_WAIT);
        Buf ar = {0};
        if (!packFolder(s->id, &ar)) { setStatus(true, "Could not read that backup."); bufFree(&ar); return true; }
        ok = request(CMD_PUSH, ar.p, ar.len, &st, &r); bufFree(&ar);
    }
    if (!ok) setStatus(true, "Lost the connection to the PC. Check the SilkSync window on the PC.");
    else setStatus(st != 0, "%s%s", st == 0 ? "" : "The PC refused: ", (char *)r.p);
    bufFree(&r);
    return true;
}

static void backupsScreen(void) {
    overlay("BACKUPS", "Reading the backups...", DLG_WAIT);
    loadSnaps();
    int sel = 0, top = 0;
    while (appletMainLoop()) {
        if (sel >= g_snapCount) sel = g_snapCount ? g_snapCount - 1 : 0;
        if (sel < top) top = sel;
        if (sel >= top + ROWS) top = sel - ROWS + 1;
        drawBackups(sel, top); gfxPresent();
        u64 k = waitButtons(HidNpadButton_AnyUp | HidNpadButton_AnyDown | HidNpadButton_A | HidNpadButton_Y | HidNpadButton_X |
                            HidNpadButton_AnyLeft | HidNpadButton_AnyRight | HidNpadButton_B | HidNpadButton_Plus | HidNpadButton_L);
        if (k & (HidNpadButton_B | HidNpadButton_Plus | HidNpadButton_L)) break;
        if ((k & HidNpadButton_AnyUp) && sel > 0) sel--;
        if ((k & HidNpadButton_AnyDown) && sel < g_snapCount - 1) sel++;
        if (k & HidNpadButton_AnyLeft) sel = sel > ROWS ? sel - ROWS : 0;   // a page at a time
        if ((k & HidNpadButton_AnyRight) && g_snapCount) sel = sel + ROWS < g_snapCount ? sel + ROWS : g_snapCount - 1;
        if (k & HidNpadButton_X) { clearSdBackups(); overlay("BACKUPS", "Reading the backups...", DLG_WAIT); loadSnaps(); }
        if ((k & (HidNpadButton_A | HidNpadButton_Y)) && g_snapCount) {
            if (restoreSnap(&g_snaps[sel], k & HidNpadButton_A)) break;
        }
    }
    free(g_snaps); g_snaps = NULL; g_snapCount = g_snapCap = 0;
}

// ================================================================ main
int main(int argc, char **argv) {
    padConfigureInput(1, HidNpadStyleSet_NpadStandard);
    padInitializeDefault(&pad);
    bool gfxOk = gfxInit();
    if (gfxOk) loadAreas();
    if (!gfxOk) {
        consoleInit(NULL); printf("SilkSync: could not load its graphics (romfs). Press + to exit.\n"); consoleUpdate(NULL);
        while (appletMainLoop()) { padUpdate(&pad); if (padGetButtonsDown(&pad) & HidNpadButton_Plus) break; svcSleepThread(16000000); }
        consoleExit(NULL); return 0;
    }
    accountInitialize(AccountServiceType_System);
    pmdmntInitialize(); pminfoInitialize();
    socketInitializeDefault();
    nifmInitialize(NifmServiceType_User);
    mkdir("sdmc:/switch/SilkSync", 0777); mkdir(BACKUP_ROOT, 0777);
    mkdir("sdmc:/config", 0777); mkdir("sdmc:/config/silksync", 0777);

    findUsers();
    if (g_userCount == 0) {
        netInfo();
        setStatus(true, "No Silksong save found on this console. Play Silksong once, then open SilkSync again.");
    } else {
        readSwitchSummary();
        overlay("SEARCHING", "Looking for SilkSync on the PC...", DLG_WAIT);
        if (!findPc()) setStatus(true, g_myIp ? "PC not found. Open SilkSync on the PC, then press X. Or press \xE2\x88\x92 to type its address."
                                                : "This Switch is not connected to Wi-Fi.");
    }
    drawScreen(); gfxPresent();
    while (appletMainLoop()) {
        u64 k = waitButtons(HidNpadButton_A | HidNpadButton_Y | HidNpadButton_X | HidNpadButton_L | HidNpadButton_R |
                            HidNpadButton_Plus | HidNpadButton_Minus);
        if (k & HidNpadButton_Plus) break;
        if (g_userCount == 0) continue;
        g_status[0] = 0;
        if ((k & HidNpadButton_R) && g_userCount > 1) { g_user = (g_user + 1) % g_userCount; readSwitchSummary(); }
        if (k & HidNpadButton_L) { backupsScreen(); if (g_havePc) helloAt(g_pc, 3000); }
        if (k & HidNpadButton_X) {
            overlay("SEARCHING", "Looking for SilkSync on the PC...", DLG_WAIT);
            readSwitchSummary();
            if (!refreshPc()) setStatus(true, "PC not found. Open SilkSync on the PC, then press X. Or press \xE2\x88\x92 to type its address.");
        }
        if (k & HidNpadButton_Minus) askPcIp();
        if (k & (HidNpadButton_A | HidNpadButton_Y)) {
            bool push = k & HidNpadButton_A;
            overlay(g_havePc ? "CHECKING" : "SEARCHING", g_havePc ? "Asking the PC for its current save..." : "Looking for SilkSync on the PC...", DLG_WAIT);
            if (!refreshPc()) setStatus(true, "PC not found. Open SilkSync on the PC, then press X. Or press \xE2\x88\x92 to type its address.");
            else if (push && !g_swRead) setStatus(true, "Could not read the Switch save.");
            else {
                bool any = false; for (int s = 1; s <= 4; s++) any |= (push ? g_sw : g_pcSlots)[s].have;
                if (!any) setStatus(true, push ? "The Switch has no save slots to send." : "The PC has no save slots to send.");
                else {
                    char body[1400];
                    confirmText(body, sizeof body, push ? g_sw : g_pcSlots, push ? "Switch" : "PC", push ? g_pcSlots : g_sw, push ? "PC" : "Switch");
                    overlay(push ? "REPLACE THE PC SAVE?" : "REPLACE THE SWITCH SAVE?", body, DLG_CONFIRM);
                    if (confirmed()) {
                        if (push) doPush(); else doPull();
                        if (g_havePc) helloAt(g_pc, 3000);
                    }
                }
            }
        }
        showLongStatus();
        drawScreen(); gfxPresent();
    }
    nifmExit(); socketExit(); pminfoExit(); pmdmntExit(); accountExit();
    gfxExit();
    return 0;
}
