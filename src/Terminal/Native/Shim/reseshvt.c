// reseshvt: the C side of resesh's libghostty-vt terminal surface.
//
// Owns one GhosttyTerminal per tab behind an SRW lock so the backend reader thread can parse
// while the UI thread reads frames and encodes input. Everything whose layout the library
// marks unstable (sized structs, implicit enum values, callback payloads) stays in this file;
// C# sees flat structs and one event callback.
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ghostty/vt.h>

#define RVT_API __declspec(dllexport)

typedef struct { void* ptr; } RvtSrwLock;
__declspec(dllimport) void __stdcall InitializeSRWLock(RvtSrwLock* lock);
__declspec(dllimport) void __stdcall AcquireSRWLockExclusive(RvtSrwLock* lock);
__declspec(dllimport) unsigned char __stdcall TryAcquireSRWLockExclusive(RvtSrwLock* lock);
__declspec(dllimport) void __stdcall ReleaseSRWLockExclusive(RvtSrwLock* lock);
__declspec(dllimport) uint64_t __stdcall GetTickCount64(void);
__declspec(dllimport) int __stdcall QueryPerformanceCounter(int64_t* count);
__declspec(dllimport) int __stdcall QueryPerformanceFrequency(int64_t* frequency);

#define RVT_ABI_VERSION 14

// ---- events -------------------------------------------------------------------------------

enum {
  RVT_EVENT_PTY = 1,        // bytes the terminal answers with (DA, DSR, ...): send to the host
  RVT_EVENT_BELL = 2,
  RVT_EVENT_TITLE = 3,      // UTF-8 title
  RVT_EVENT_PWD = 4,        // raw OSC 7 URI or OSC 9;9 / 1337 path
  RVT_EVENT_CLIPBOARD = 5,  // UTF-8 text a program copied (OSC 52)
  RVT_EVENT_OSC = 6,        // unknown OSC content, "number;payload"
  RVT_EVENT_SEMANTIC = 7,   // RvtSemanticEvent followed by the UTF-8 command line (OSC 133)
  RVT_EVENT_COMPRESS = 8,   // scrollback changed: call rvt_compress once the terminal is idle
};

// Shell integration step, captured while the output is parsed (the C# side handles it
// later, after more output may have arrived, so positions are taken here).
typedef struct {
  int32_t kind;          // 1 prompt start, 2 input start, 3 output start, 4 command end
  int32_t prompt_kind;   // 0 primary, 1 right, 2 continuation, 3 secondary
  int32_t has_exit;
  int32_t exit_code;
  int32_t cursor_line;   // absolute line (scrollback + active row)
  int32_t cursor_x;
  uint32_t marker;       // marker at the cursor line, owned by the receiver (0 if none)
  uint32_t command_len;  // bytes of command text that follow this struct
} RvtSemanticEvent;
_Static_assert(sizeof(RvtSemanticEvent) == 32, "RvtSemanticEvent layout must match C#");

#define RVT_INITIAL_MARKERS 4096u
#define RVT_MAX_MARKERS (1u << 20)

// Called synchronously on the thread that wrote output, with the terminal lock held. The
// handler must copy what it needs and must not call back into this library.
typedef void (*RvtEventFn)(void* user, int kind, const uint8_t* data, size_t len);

// ---- cells --------------------------------------------------------------------------------

#define RVT_BOLD 1u
#define RVT_ITALIC 2u
#define RVT_UNDERLINE 4u
#define RVT_STRIKE 8u
#define RVT_DEFAULT_BG 16u
#define RVT_FAINT 32u
#define RVT_INVISIBLE 64u
#define RVT_SELECTED 128u
#define RVT_MATCH 256u
#define RVT_MATCH_CURRENT 512u
#define RVT_UL_STYLE_SHIFT 10   // bits 10-12: GHOSTTY_SGR_UNDERLINE_* when RVT_UNDERLINE is set
#define RVT_OVERLINE 8192u
#define RVT_UL_DEFAULT 0x01000000u // ul: no underline color, draw in the foreground
#define RVT_MAX_SPANS 512

typedef struct { uint16_t y, x0, x1, current; } RvtSpan;

typedef struct {
  uint32_t cp;      // base codepoint, 0 when empty
  uint32_t fg;      // 0x00RRGGBB, inverse applied
  uint32_t bg;      // 0x00RRGGBB, inverse applied
  uint16_t flags;   // RVT_*
  uint8_t wide;     // GhosttyCellWide
  uint8_t glen;     // grapheme codepoint count
  uint32_t ul;      // underline color 0x00RRGGBB, or RVT_UL_DEFAULT
} RvtCell;
_Static_assert(sizeof(RvtCell) == 20, "RvtCell layout must match TerminalCell");

typedef struct {
  uint32_t default_fg;
  uint32_t default_bg;
  uint32_t cursor_color;
  uint16_t cursor_x;
  uint16_t cursor_y;
  uint8_t cursor_visible;
  uint8_t cursor_style;   // 0 block, 1 bar, 2 underline, 3 hollow block
  uint8_t cursor_blinking;
  uint8_t dirty;          // GhosttyRenderStateDirty before cleaning
  uint16_t dirty_rows;
  uint16_t alternate;     // the alternate screen is active
  uint64_t scroll_total;  // rows in the scrollable area
  uint64_t scroll_offset; // first viewport row within it
  uint64_t scroll_len;    // viewport rows
  uint8_t render_held;    // mid-frame: keep polling until release or the 1s timeout; rows, if any, are the last completed frame
  uint8_t mouse_shape;    // GhosttyMouseShape the program requested through OSC 22
} RvtFrameInfo;
_Static_assert(sizeof(RvtFrameInfo) == 56, "RvtFrameInfo layout must match GhosttyFrameInfo");

typedef struct {
  GhosttyTerminal term;
  GhosttyRenderState rs;
  GhosttyRenderStateRowIterator it;
  GhosttyRenderStateRowCells cells;
  GhosttyKeyEncoder keys;
  GhosttyKeyEvent key;
  GhosttyMouseEncoder mouse;
  GhosttyMouseEvent mouse_event;
  GhosttyTrackedGridRef* markers; // index = marker id - 1, stable across growth
  uint32_t marker_capacity;
  uint32_t marker_hint;
  GhosttySearch search;
  GhosttySelectionGesture gesture;
  GhosttyFormatter line_formatter; // plain text of one line at a time (line_text_locked); created on first use
  GhosttySelectionGestureEvent gesture_events[4]; // press, release, drag, autoscroll tick
  bool searching;
  RvtSpan spans[RVT_MAX_SPANS];
  int span_count;
  uint32_t span_hash;
  GhosttySelection match_buf[RVT_MAX_SPANS];
  GhosttySelection* search_buf;
  size_t search_buf_cap;
  RvtSrwLock lock;
  volatile long waiting; // callers other than rvt_write blocked in lock()
  RvtEventFn on_event;
  void* user;
  uint32_t cell_w, cell_h, screen_w, screen_h;
  bool render_held;
  uint64_t hold_started_ms;
  // Synchronized-output snapshots (see rvt_write). rs_lock guards rs, it, cells and the snap_
  // fields; rvt_read_frame takes it before the terminal lock, the writer only ever tries it.
  RvtSrwLock rs_lock;
  volatile bool wants_snapshot; // the renderer found the terminal mid-frame: snapshot frame ends
  bool hold_released;           // a hold ended during the current slice
  bool snap_ready;              // rs holds a completed frame the renderer hasn't read
  uint8_t esu_match;            // bytes of "ESC [ ? 2026 l" matched at the end of the last slice
  GhosttyTerminalScrollbar snap_bar;
  uint8_t snap_alternate, snap_mouse_shape;
  uint64_t compress_activity; // libghostty-vt activity token when compression was last scheduled
  bool compress_scheduled;    // RVT_EVENT_COMPRESS sent and rvt_compress hasn't finished
  bool compress_output;       // received output since the last timer tick
  bool compress_deferred;     // already gave a stream of output one idle interval
  // Multi-codepoint graphemes of the cells the renderer last read, per viewport row (see
  // rvt_frame_graphemes). Guarded by rs_lock, like the render state they are copied from.
  struct RvtGraphemeRow* grapheme_rows;
  uint16_t grapheme_row_count;
} RvtTerm;

// One row's grapheme clusters: entries point into a codepoint pool, both reused across frames.
typedef struct { uint16_t x; uint16_t len; uint32_t offset; } RvtGrapheme;
typedef struct RvtGraphemeRow {
  RvtGrapheme* items;
  uint32_t count, capacity;
  uint32_t* pool;
  uint32_t pool_len, pool_capacity;
} RvtGraphemeRow;

#define RVT_MAX_GRAPHEME 32

static void free_grapheme_rows(RvtTerm* t) {
  for (uint16_t i = 0; i < t->grapheme_row_count; i++) {
    free(t->grapheme_rows[i].items);
    free(t->grapheme_rows[i].pool);
  }
  free(t->grapheme_rows);
  t->grapheme_rows = NULL;
  t->grapheme_row_count = 0;
}

// Appends one cell's codepoints to its row. False when memory ran out (the cell then draws
// its base codepoint alone).
static bool push_grapheme(RvtGraphemeRow* row, uint16_t x, const uint32_t* cps, uint16_t len) {
  if (row->count == row->capacity) {
    uint32_t cap = row->capacity ? row->capacity * 2 : 8;
    RvtGrapheme* items = realloc(row->items, cap * sizeof *items);
    if (!items) return false;
    row->items = items;
    row->capacity = cap;
  }
  if (row->pool_len + len > row->pool_capacity) {
    uint32_t cap = row->pool_capacity ? row->pool_capacity * 2 : 64;
    while (cap < row->pool_len + len) cap *= 2;
    uint32_t* pool = realloc(row->pool, cap * sizeof *pool);
    if (!pool) return false;
    row->pool = pool;
    row->pool_capacity = cap;
  }
  memcpy(row->pool + row->pool_len, cps, len * sizeof *cps);
  RvtGrapheme g = { x, len, row->pool_len };
  row->items[row->count++] = g;
  row->pool_len += len;
  return true;
}

static uint32_t pack(GhosttyColorRgb c) { return ((uint32_t)c.r << 16) | ((uint32_t)c.g << 8) | c.b; }
static GhosttyColorRgb unpack(uint32_t v) {
  GhosttyColorRgb c = { (uint8_t)(v >> 16), (uint8_t)(v >> 8), (uint8_t)v };
  return c;
}

static void emit(RvtTerm* t, int kind, const uint8_t* data, size_t len) {
  if (t->on_event) t->on_event(t->user, kind, data, len);
}

// Everything but rvt_write counts itself while it waits, so a long write can step aside.
static void lock(RvtTerm* t) {
  __atomic_fetch_add(&t->waiting, 1, __ATOMIC_SEQ_CST);
  AcquireSRWLockExclusive(&t->lock);
  __atomic_fetch_sub(&t->waiting, 1, __ATOMIC_SEQ_CST);
}

// Search, copy and line reads can expand old pages without changing the activity
// token. Coalesce those reads into the same idle pass as writes. Live screen
// reads (including the annotation worker's regular refresh) need no pass.
static void schedule_compression(RvtTerm* t, int32_t first_read) {
  if (t->compress_scheduled) return;
  uint64_t activity;
  if (ghostty_terminal_compression_activity(t->term, &activity) != GHOSTTY_SUCCESS) return;
  if (activity == t->compress_activity) {
    if (first_read < 0) return;
    size_t history = 0;
    ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SCROLLBACK_ROWS, &history);
    if ((size_t)first_read >= history) return;
  }
  t->compress_activity = activity;
  t->compress_scheduled = true;
  emit(t, RVT_EVENT_COMPRESS, NULL, 0);
}

static void unlock_after_read(RvtTerm* t, int32_t first) {
  schedule_compression(t, first);
  ReleaseSRWLockExclusive(&t->lock);
}

static void unlock(RvtTerm* t) {
  unlock_after_read(t, -1);
}

// ---- markers and lines (caller holds the lock) ---------------------------------------------

static bool alternate_active(RvtTerm* t) {
  GhosttyTerminalScreen screen = GHOSTTY_TERMINAL_SCREEN_PRIMARY;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN, &screen);
  return screen != GHOSTTY_TERMINAL_SCREEN_PRIMARY;
}

static int32_t cursor_line(RvtTerm* t, uint16_t* x) {
  uint16_t cx = 0, cy = 0;
  size_t scrollback = 0;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_CURSOR_X, &cx);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_CURSOR_Y, &cy);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SCROLLBACK_ROWS, &scrollback);
  if (x) *x = cx;
  return (int32_t)(scrollback + cy);
}

static uint32_t marker_new_locked(RvtTerm* t, int32_t line) {
  if (line < 0) return 0;
  uint32_t i = t->marker_capacity;
  for (uint32_t n = 0; n < t->marker_capacity; n++) {
    uint32_t candidate = (t->marker_hint + n) % t->marker_capacity;
    if (!t->markers[candidate]) { i = candidate; break; }
  }
  if (i == t->marker_capacity) {
    if (t->marker_capacity >= RVT_MAX_MARKERS) return 0;
    uint32_t capacity = t->marker_capacity ? t->marker_capacity * 2 : RVT_INITIAL_MARKERS;
    GhosttyTrackedGridRef* markers = (GhosttyTrackedGridRef*)realloc(t->markers, (size_t)capacity * sizeof *markers);
    if (!markers) return 0;
    memset(markers + t->marker_capacity, 0, (size_t)(capacity - t->marker_capacity) * sizeof *markers);
    t->markers = markers;
    t->marker_capacity = capacity;
  }
  GhosttyPoint pt = { .tag = GHOSTTY_POINT_TAG_SCREEN, .value = { .coordinate = { .x = 0, .y = (uint32_t)line } } };
  if (ghostty_terminal_grid_ref_track(t->term, pt, &t->markers[i]) != GHOSTTY_SUCCESS) {
    t->markers[i] = NULL;
    return 0;
  }
  t->marker_hint = i + 1;
  return i + 1;
}

static void on_render_hold(GhosttyTerminal term, void* user, bool held) {
  (void)term;
  RvtTerm* t = (RvtTerm*)user;
  // This callback runs with our terminal lock held, at the exact start of the hold.
  if (held) t->hold_started_ms = GetTickCount64();
  else t->hold_released = true;
  t->render_held = held;
}

static void on_write_pty(GhosttyTerminal term, void* user, const uint8_t* data, size_t len) {
  (void)term;
  emit((RvtTerm*)user, RVT_EVENT_PTY, data, len);
}

static void on_bell(GhosttyTerminal term, void* user) {
  (void)term;
  emit((RvtTerm*)user, RVT_EVENT_BELL, NULL, 0);
}

static void on_title(GhosttyTerminal term, void* user) {
  GhosttyString s = { 0 };
  if (ghostty_terminal_get(term, GHOSTTY_TERMINAL_DATA_TITLE, &s) == GHOSTTY_SUCCESS)
    emit((RvtTerm*)user, RVT_EVENT_TITLE, s.ptr, s.len);
}

static void on_pwd(GhosttyTerminal term, void* user) {
  GhosttyString s = { 0 };
  if (ghostty_terminal_get(term, GHOSTTY_TERMINAL_DATA_PWD, &s) == GHOSTTY_SUCCESS)
    emit((RvtTerm*)user, RVT_EVENT_PWD, s.ptr, s.len);
}

static void on_clipboard_write(GhosttyTerminal term, void* user, const GhosttyClipboardWrite* write) {
  (void)term;
  // Kitty clipboard writes (OSC 5522) can carry several types in any order; copy the plain
  // text one, so text/html arriving first doesn't put markup on the clipboard. Writes with
  // no plain text are answered unsupported rather than copied in some other form.
  GhosttyClipboardWriteResult result = GHOSTTY_CLIPBOARD_WRITE_RESULT_UNSUPPORTED;
  for (size_t i = 0; i < write->contents_len; i++) {
    const GhosttyClipboardContent* c = &write->contents[i];
    if (c->mime.len >= 10 && memcmp(c->mime.ptr, "text/plain", 10) == 0 &&
        (c->mime.len == 10 || c->mime.ptr[10] == ';')) {
      emit((RvtTerm*)user, RVT_EVENT_CLIPBOARD, c->data.ptr, c->data.len);
      result = GHOSTTY_CLIPBOARD_WRITE_RESULT_SUCCESS;
      break;
    }
  }
  if (write->reply) {
    GhosttyClipboardWriteReply reply = GHOSTTY_INIT_SIZED(GhosttyClipboardWriteReply);
    reply.result = result;
    reply.remember = false;
    write->reply(write, &reply);
  }
}

static void on_semantic(GhosttyTerminal term, void* user, const GhosttyTerminalSemanticPrompt* ev) {
  (void)term;
  RvtTerm* t = (RvtTerm*)user;
  if (alternate_active(t)) return; // marks belong to the normal screen, as in terminal.html
  _Alignas(RvtSemanticEvent) uint8_t buf[sizeof(RvtSemanticEvent) + 4096];
  RvtSemanticEvent* e = (RvtSemanticEvent*)buf;
  memset(e, 0, sizeof *e);
  e->kind = (int32_t)ev->kind;
  e->prompt_kind = (int32_t)ev->prompt_kind;
  e->has_exit = ev->has_exit_code ? 1 : 0;
  e->exit_code = ev->exit_code;
  uint16_t x = 0;
  e->cursor_line = cursor_line(t, &x);
  e->cursor_x = x;
  e->marker = marker_new_locked(t, e->cursor_line);
  size_t n = ev->command.len < 4096 ? ev->command.len : 4096;
  if (n) memcpy(buf + sizeof *e, ev->command.ptr, n);
  e->command_len = (uint32_t)n;
  emit(t, RVT_EVENT_SEMANTIC, buf, sizeof *e + n);
}

static void on_unknown(GhosttyTerminal term, void* user, const GhosttyTerminalUnknownSequence* seq) {
  (void)term;
  if (seq->tag == GHOSTTY_TERMINAL_UNKNOWN_SEQUENCE_OSC && !seq->value.osc.truncated)
    emit((RvtTerm*)user, RVT_EVENT_OSC, seq->value.osc.content.ptr, seq->value.osc.content.len);
}

// OSC 9 / OSC 777 notifications and OSC 9;4 progress are parsed by libghostty-vt; they are
// handed on rebuilt as the raw OSC content terminal.html forwarded ("9;body",
// "777;notify;title;body", "9;4;state;progress"), so the host parses one format.
static void emit_osc_text(RvtTerm* t, const char* head, const GhosttyString* a, const GhosttyString* b) {
  uint8_t buf[4096];
  size_t n = 0;
  size_t head_len = strlen(head);
  memcpy(buf, head, head_len);
  n = head_len;
  const GhosttyString* parts[2] = { a, b };
  for (int i = 0; i < 2; i++) {
    if (!parts[i]) continue;
    if (i == 1) {
      if (n >= sizeof buf) break;
      buf[n++] = ';';
    }
    size_t room = sizeof buf - n;
    size_t len = parts[i]->len < room ? parts[i]->len : room;
    if (len > 0 && parts[i]->ptr) {
      memcpy(buf + n, parts[i]->ptr, len);
      n += len;
    }
  }
  emit(t, RVT_EVENT_OSC, buf, n);
}

static void on_notification(GhosttyTerminal term, void* user, const GhosttyTerminalDesktopNotification* note) {
  (void)term;
  if (note->title.len > 0)
    emit_osc_text((RvtTerm*)user, "777;notify;", &note->title, &note->body);
  else
    emit_osc_text((RvtTerm*)user, "9;", &note->body, NULL);
}

static void on_progress(GhosttyTerminal term, void* user, const GhosttyTerminalProgressReport* report) {
  (void)term;
  char buf[32];
  int n = report->progress >= 0
    ? snprintf(buf, sizeof buf, "9;4;%d;%d", (int)report->state, (int)report->progress)
    : snprintf(buf, sizeof buf, "9;4;%d", (int)report->state);
  if (n > 0) emit((RvtTerm*)user, RVT_EVENT_OSC, (const uint8_t*)buf, (size_t)n);
}

// OSC 7501 program status. libghostty-vt hands over decoded fields, so the report travels as
// "7501;state;kind;progress" followed by id, app, title and message, each behind a unit
// separator (0x1F): the text fields never contain control characters, and the message goes
// last so a report too long for the buffer loses only its tail.
static void on_program_status(GhosttyTerminal term, void* user, const GhosttyTerminalProgramStatus* status) {
  (void)term;
  uint8_t buf[4096];
  int head = snprintf((char*)buf, sizeof buf, "7501;%d;%d;%d",
    (int)status->state, (int)status->kind, (int)status->progress);
  if (head <= 0) return;
  size_t n = (size_t)head;
  const GhosttyString* fields[4] = { &status->id, &status->app, &status->title, &status->message };
  for (int i = 0; i < 4 && n < sizeof buf; i++) {
    buf[n++] = 0x1F;
    size_t room = sizeof buf - n;
    size_t len = fields[i]->len < room ? fields[i]->len : room;
    if (len > 0 && fields[i]->ptr) {
      memcpy(buf + n, fields[i]->ptr, len);
      n += len;
    }
  }
  emit((RvtTerm*)user, RVT_EVENT_OSC, buf, n);
}

// CSI > q: Claude Code enables synchronized output only for terminals that answer
// (DECISIONS.md, "XTVERSION reply"); the page answered "Resesh".
static GhosttyString on_xtversion(GhosttyTerminal term, void* user) {
  (void)term; (void)user;
  GhosttyString s = { (const uint8_t*)"Resesh", 6 };
  return s;
}

// XTWINOPS size queries (CSI 14/16/18/19 t) and mode 2048 resize reports. Without this
// callback libghostty-vt ignores them, so programs that ask (esctest2 before every test,
// TUIs over SSH) wait for a reply that never comes. Runs under the lock, inside rvt_write.
static bool on_size(GhosttyTerminal term, void* user, GhosttySizeReportSize* out) {
  RvtTerm* t = (RvtTerm*)user;
  uint16_t cols = 0, rows = 0;
  ghostty_terminal_get(term, GHOSTTY_TERMINAL_DATA_COLS, &cols);
  ghostty_terminal_get(term, GHOSTTY_TERMINAL_DATA_ROWS, &rows);
  out->columns = cols;
  out->rows = rows;
  out->cell_width = t->cell_w;
  out->cell_height = t->cell_h;
  return true;
}

RVT_API int rvt_abi_version(void) { return RVT_ABI_VERSION; }

RVT_API RvtTerm* rvt_new(uint16_t cols, uint16_t rows, size_t scrollback_lines, RvtEventFn on_event, void* user) {
  RvtTerm* t = (RvtTerm*)calloc(1, sizeof *t);
  if (!t) return NULL;
  InitializeSRWLock(&t->lock);
  InitializeSRWLock(&t->rs_lock);
  t->on_event = on_event;
  t->user = user;
  if (ghostty_terminal_new(NULL, &t->term, cols, rows) != GHOSTTY_SUCCESS ||
      ghostty_render_state_new(NULL, &t->rs) != GHOSTTY_SUCCESS ||
      ghostty_render_state_row_iterator_new(NULL, &t->it) != GHOSTTY_SUCCESS ||
      ghostty_render_state_row_cells_new(NULL, &t->cells) != GHOSTTY_SUCCESS ||
      ghostty_key_encoder_new(NULL, &t->keys) != GHOSTTY_SUCCESS ||
      ghostty_key_event_new(NULL, &t->key) != GHOSTTY_SUCCESS ||
      ghostty_mouse_encoder_new(NULL, &t->mouse) != GHOSTTY_SUCCESS ||
      ghostty_mouse_event_new(NULL, &t->mouse_event) != GHOSTTY_SUCCESS) {
    // Partial construction: free what exists.
    if (t->mouse_event) ghostty_mouse_event_free(t->mouse_event);
    if (t->mouse) ghostty_mouse_encoder_free(t->mouse);
    if (t->key) ghostty_key_event_free(t->key);
    if (t->keys) ghostty_key_encoder_free(t->keys);
    if (t->cells) ghostty_render_state_row_cells_free(t->cells);
    if (t->it) ghostty_render_state_row_iterator_free(t->it);
    if (t->rs) ghostty_render_state_free(t->rs);
    if (t->term) ghostty_terminal_free(t->term);
    free(t);
    return NULL;
  }
  // The default byte cap (one page) keeps only a few hundred rows of a wide terminal; the line
  // limit is what the user configures.
  size_t unlimited = SIZE_MAX;
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_BYTES, &unlimited);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_LINES, &scrollback_lines);
  // Cluster graphemes (emoji ZWJ sequences, flags, combining marks) into one cell, like
  // Ghostty itself; programs can still turn mode 2027 off.
  GhosttyTerminalModeConfig grapheme = { GHOSTTY_MODE_GRAPHEME_CLUSTER, true };
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_MODE_DEFAULT, &grapheme);
  // The renderer doesn't draw Kitty images, so turn the protocol off: programs then see it
  // unsupported and fall back, rather than spending up to 10 MB a tab on invisible images.
  uint64_t kitty_images = 0;
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_STORAGE_LIMIT, &kitty_images);
  size_t unknown_max = 4096;
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_UNKNOWN_MAX_BYTES, &unknown_max);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_USERDATA, t);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_WRITE_PTY, (const void*)on_write_pty);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_BELL, (const void*)on_bell);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_TITLE_CHANGED, (const void*)on_title);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_PWD_CHANGED, (const void*)on_pwd);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_CLIPBOARD_WRITE, (const void*)on_clipboard_write);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_UNKNOWN_SEQUENCE, (const void*)on_unknown);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SEMANTIC_PROMPT, (const void*)on_semantic);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_DESKTOP_NOTIFICATION, (const void*)on_notification);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_PROGRESS_REPORT, (const void*)on_progress);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_PROGRAM_STATUS, (const void*)on_program_status);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_XTVERSION, (const void*)on_xtversion);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SIZE, (const void*)on_size);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_RENDER_HOLD, (const void*)on_render_hold);
  bool track_last_cell = true;
  ghostty_mouse_encoder_set(t->mouse, GHOSTTY_MOUSE_ENCODER_OPT_TRACK_LAST_CELL, &track_last_cell);
  ghostty_terminal_compression_activity(t->term, &t->compress_activity);
  return t;
}

RVT_API void rvt_free(RvtTerm* t) {
  if (!t) return;
  // Same lock order as rvt_read_frame (rs_lock before lock) so no reader can still touch
  // render state or grapheme rows while teardown runs.
  AcquireSRWLockExclusive(&t->rs_lock);
  lock(t);
  for (uint32_t i = 0; i < t->marker_capacity; i++)
    if (t->markers[i]) ghostty_tracked_grid_ref_free(t->markers[i]);
  free(t->markers);
  if (t->search) ghostty_search_free(t->search);
  free(t->search_buf);
  ghostty_formatter_free(t->line_formatter);
  if (t->gesture) ghostty_selection_gesture_free(t->gesture, t->term);
  for (int i = 0; i < 4; i++)
    if (t->gesture_events[i]) ghostty_selection_gesture_event_free(t->gesture_events[i]);
  ghostty_mouse_event_free(t->mouse_event);
  ghostty_mouse_encoder_free(t->mouse);
  ghostty_key_event_free(t->key);
  ghostty_key_encoder_free(t->keys);
  ghostty_render_state_row_cells_free(t->cells);
  ghostty_render_state_row_iterator_free(t->it);
  ghostty_render_state_free(t->rs);
  ghostty_terminal_free(t->term);
  free_grapheme_rows(t);
  ReleaseSRWLockExclusive(&t->lock); // not unlock(): the terminal is gone
  ReleaseSRWLockExclusive(&t->rs_lock);
  free(t);
}

enum { RVT_COMPRESS_DONE = 0, RVT_COMPRESS_PENDING = 1, RVT_COMPRESS_WAIT = 2 };

// One bounded step of scrollback compression, for the host's idle timer after
// RVT_EVENT_COMPRESS. Never waits for the lock. WAIT: the terminal is busy or changed since
// the last call, so try again after the idle delay; PENDING: call again soon; DONE: stop
// until the next RVT_EVENT_COMPRESS.
RVT_API int rvt_compress(RvtTerm* t) {
  if (!t) return RVT_COMPRESS_DONE;
  if (!TryAcquireSRWLockExclusive(&t->lock)) return RVT_COMPRESS_WAIT;
  int status = RVT_COMPRESS_WAIT;
  uint64_t activity = 0;
  ghostty_terminal_compression_activity(t->term, &activity);
  // Wait out short bursts and viewport motion. On a continuous feed an idle
  // interval may never come, so let the next tick work on cold pages. The
  // host still yields the lock after each step and bounds the slice to 2 ms.
  const bool changed = activity != t->compress_activity;
  const bool streaming = t->compress_output && t->compress_deferred;
  t->compress_activity = activity;
  t->compress_deferred = changed && t->compress_output && !streaming;
  t->compress_output = false;
  if (!changed || streaming) {
    GhosttyTerminalCompressionResult result = GHOSTTY_TERMINAL_COMPRESSION_RESULT_COMPLETE;
    ghostty_terminal_compress(t->term, GHOSTTY_TERMINAL_COMPRESSION_MODE_INCREMENTAL, &result);
    if (result == GHOSTTY_TERMINAL_COMPRESSION_RESULT_PENDING) {
      status = RVT_COMPRESS_PENDING;
    } else {
      status = RVT_COMPRESS_DONE;
      // Unsupported stays unsupported, so leave it scheduled and never ask again.
      t->compress_scheduled = result == GHOSTTY_TERMINAL_COMPRESSION_RESULT_UNSUPPORTED;
    }
  }
  ReleaseSRWLockExclusive(&t->lock); // not unlock(): this mustn't schedule itself
  return status;
}

// Bytes of physical memory both screens' pages hold (compressed pages count their
// compressed size).
RVT_API uint64_t rvt_resident_bytes(RvtTerm* t) {
  if (!t) return 0;
  GhosttyTerminalMemoryUsage usage = GHOSTTY_INIT_SIZED(GhosttyTerminalMemoryUsage);
  lock(t);
  GhosttyResult r = ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MEMORY_USAGE, &usage);
  unlock(t);
  return r == GHOSTTY_SUCCESS ? usage.primary_resident_bytes + usage.alternate_resident_bytes : 0;
}

// Output is parsed in slices, releasing the lock between them: an SSH read can be 32 KB or
// more, which takes milliseconds to parse when every line scrolls a full scrollback, and the
// UI thread's frame and line reads would otherwise wait for all of it. SRW locks let the
// releasing thread barge back in, so between slices the writer spins briefly while anyone
// waits, letting the woken waiter take the lock first. Spin, not SwitchToThread: yielding
// can hand the writer's whole time slice (~15 ms) to an unrelated thread, which capped SSH
// floods at 25 MB/s once a background reader waited for the lock often.
#define RVT_WRITE_SLICE 4096
#define RVT_WAITER_SPIN_US 100

static void let_waiter_in(RvtTerm* t) {
  if (__atomic_load_n(&t->waiting, __ATOMIC_SEQ_CST) == 0) return;
  int64_t frequency = 0, start = 0, now = 0;
  QueryPerformanceFrequency(&frequency);
  QueryPerformanceCounter(&start);
  const int64_t limit = frequency * RVT_WAITER_SPIN_US / 1000000;
  do {
#if defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#elif defined(__aarch64__)
    __asm__ volatile("yield");
#endif
    QueryPerformanceCounter(&now);
  } while (__atomic_load_n(&t->waiting, __ATOMIC_SEQ_CST) > 0 && now - start < limit);
}

// Synchronized output (mode 2026) holds the renderer until the program ends its frame. When
// frames arrive back to back faster than they parse (notcurses' grid demo sends 475 KB
// frames), the terminal is nearly always mid-frame, the renderer's once-per-composition
// check never lands between frames, and the screen freezes on the last frame drawn before
// the flood. So once the renderer has been turned away, the writer cuts its slices just
// after each "end synchronized update" and snapshots the completed frame into the render
// state, which the renderer draws while the next frame is still arriving.
static const uint8_t RVT_ESU[] = { 0x1B, '[', '?', '2', '0', '2', '6', 'l' };

// Length of the slice up to and including the first ESU, or n. The match carries across
// slices and writes, so a sequence split between two SSH reads still cuts.
static size_t cut_after_esu(RvtTerm* t, const uint8_t* p, size_t n) {
  uint8_t m = t->esu_match;
  for (size_t i = 0; i < n; i++) {
    if (p[i] == RVT_ESU[m]) {
      if (++m == sizeof RVT_ESU) { t->esu_match = 0; return i + 1; }
    } else {
      m = p[i] == 0x1B ? 1 : 0;
    }
  }
  t->esu_match = m;
  return n;
}

// Under the terminal lock, right after a frame ended. Skipped when the renderer is reading
// the render state: it is about to take the terminal lock and will see the frame itself or
// poll again.
static void snapshot_frame(RvtTerm* t) {
  if (!TryAcquireSRWLockExclusive(&t->rs_lock)) return;
  ghostty_render_state_begin_update(t->rs, t->term);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &t->snap_bar);
  t->snap_alternate = alternate_active(t) ? 1 : 0;
  GhosttyMouseShape shape = GHOSTTY_MOUSE_SHAPE_TEXT;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MOUSE_SHAPE, &shape);
  t->snap_mouse_shape = (uint8_t)shape;
  ghostty_render_state_end_update(t->rs);
  t->snap_ready = true;
  ReleaseSRWLockExclusive(&t->rs_lock);
}

RVT_API void rvt_write(RvtTerm* t, const uint8_t* data, size_t len) {
  if (!t || !data || len == 0) return;
  size_t offset = 0;
  while (offset < len) {
    size_t n = len - offset < RVT_WRITE_SLICE ? len - offset : RVT_WRITE_SLICE;
    const bool snapshots = __atomic_load_n(&t->wants_snapshot, __ATOMIC_RELAXED);
    if (snapshots) n = cut_after_esu(t, data + offset, n);
    else t->esu_match = 0;
    AcquireSRWLockExclusive(&t->lock);
    t->hold_released = false;
    t->compress_output = true;
    ghostty_terminal_vt_write(t->term, data + offset, n);
    if (snapshots && t->hold_released && !t->render_held) snapshot_frame(t);
    unlock(t);
    offset += n;
    if (offset < len) let_waiter_in(t);
  }
}

RVT_API void rvt_resize(RvtTerm* t, uint16_t cols, uint16_t rows, uint32_t cell_w, uint32_t cell_h) {
  if (!t || cols == 0 || rows == 0) return;
  lock(t);
  t->cell_w = cell_w; t->cell_h = cell_h;
  uint64_t sw = (uint64_t)cols * cell_w;
  uint64_t sh = (uint64_t)rows * cell_h;
  t->screen_w = sw > UINT32_MAX ? UINT32_MAX : (uint32_t)sw;
  t->screen_h = sh > UINT32_MAX ? UINT32_MAX : (uint32_t)sh;
  ghostty_terminal_resize(t->term, cols, rows, cell_w, cell_h);
  t->snap_ready = false; // sized for the old grid
  unlock(t);
}

RVT_API void rvt_set_scrollback(RvtTerm* t, size_t lines) {
  if (!t) return;
  lock(t);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_LINES, &lines);
  unlock(t);
}

// palette16: the theme's 16 ANSI colors; the 6x6x6 cube and gray ramp stay xterm-standard.
RVT_API void rvt_set_colors(RvtTerm* t, uint32_t fg, uint32_t bg, uint32_t cursor, const uint32_t* palette16) {
  if (!t || !palette16) return;
  GhosttyColorRgb palette[256];
  ghostty_color_palette_default(palette);
  for (int i = 0; i < 16; i++) palette[i] = unpack(palette16[i]);
  GhosttyColorRgb f = unpack(fg), b = unpack(bg), c = unpack(cursor);
  lock(t);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_COLOR_FOREGROUND, &f);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_COLOR_BACKGROUND, &b);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_COLOR_CURSOR, &c);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_COLOR_PALETTE, palette);
  unlock(t);
}

// ---- frames -------------------------------------------------------------------------------

static uint32_t resolve(GhosttyStyleColor c, const GhosttyRenderStateColors* colors, uint32_t fallback) {
  switch (c.tag) {
    case GHOSTTY_STYLE_COLOR_RGB: return pack(c.value.rgb);
    case GHOSTTY_STYLE_COLOR_PALETTE: return pack(colors->palette[c.value.palette]);
    default: return fallback;
  }
}

static bool same_selection(const GhosttySelection* a, const GhosttySelection* b) {
  return memcmp(&a->start, &b->start, sizeof a->start) == 0 && memcmp(&a->end, &b->end, sizeof a->end) == 0;
}

// Under the lock: refresh the search and turn on-screen matches into per-row spans.
static void collect_spans(RvtTerm* t, uint16_t rows) {
  t->span_count = 0;
  uint32_t hash = 2166136261u;
  if (t->searching && t->search) {
    GhosttySearchStatus status = GHOSTTY_SEARCH_STATUS_FEED_REQUIRED;
    ghostty_search_feed(t->search);
    for (int i = 0; i < 64; i++) {
      if (ghostty_search_tick(t->search, &status) != GHOSTTY_SUCCESS || status != GHOSTTY_SEARCH_STATUS_RUNNING) break;
    }
    GhosttySelectionBuffer buf = { t->match_buf, RVT_MAX_SPANS, 0 };
    GhosttySelection current = {0};
    bool has_current = ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_SELECTED_MATCH, &current) == GHOSTTY_SUCCESS;
    // More on-screen matches than the buffer holds: highlight none rather than read garbage.
    if (ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_VIEWPORT_MATCHES, &buf) == GHOSTTY_SUCCESS) {
      size_t n = buf.len < RVT_MAX_SPANS ? buf.len : RVT_MAX_SPANS;
      for (size_t i = 0; i < n && t->span_count < RVT_MAX_SPANS; i++) {
        GhosttyPointCoordinate a, b;
        if (ghostty_terminal_point_from_grid_ref(t->term, &t->match_buf[i].start, GHOSTTY_POINT_TAG_VIEWPORT, &a) != GHOSTTY_SUCCESS ||
            ghostty_terminal_point_from_grid_ref(t->term, &t->match_buf[i].end, GHOSTTY_POINT_TAG_VIEWPORT, &b) != GHOSTTY_SUCCESS)
          continue;
        uint16_t cur = has_current && same_selection(&t->match_buf[i], &current) ? 1 : 0;
        for (uint32_t y = a.y; y <= b.y && y < rows && t->span_count < RVT_MAX_SPANS; y++) {
          RvtSpan sp = { (uint16_t)y, y == a.y ? a.x : 0, y == b.y ? b.x : 0xFFFF, cur };
          t->spans[t->span_count++] = sp;
          hash = (hash ^ (sp.y | ((uint32_t)sp.x0 << 16))) * 16777619u;
          hash = (hash ^ (sp.x1 | ((uint32_t)sp.current << 16))) * 16777619u;
        }
      }
    }
  }
  t->span_hash = t->span_count ? hash : 0;
}

static void apply_spans(const RvtTerm* t, RvtCell* row, uint16_t y, uint16_t cols) {
  for (int i = 0; i < t->span_count; i++) {
    const RvtSpan* sp = &t->spans[i];
    if (sp->y != y) continue;
    uint16_t end = sp->x1 < cols ? sp->x1 : (uint16_t)(cols - 1);
    for (uint16_t x = sp->x0; x <= end && x < cols; x++) {
      row[x].flags |= sp->current ? RVT_MATCH_CURRENT : RVT_MATCH;
      if (sp->current) row[x].fg = 0x1E1E1E; // dark text on the bright current-match color
    }
  }
}

// Captures the terminal under the lock (cheap), then copies dirty rows into out[y * cols + x]
// outside it, flags them in dirty_rows and cleans the render state. force_all re-reads every
// row (after a resize or a lost frame). Returns the number of rows copied.
// During synchronized output render_held is one and the caller keeps polling for release. If
// a frame completed since the last read (see snapshot_frame), its rows are copied as usual;
// otherwise nothing is copied, dirty/dirty_rows are zero and the caller keeps its previous frame.
static int read_frame(RvtTerm* t, RvtCell* out, uint16_t cols, uint16_t rows, uint8_t* dirty_rows,
                      int force_all, RvtFrameInfo* info) {
  GhosttyTerminalScrollbar bar = { 0 };
  lock(t);
  if (t->render_held && GetTickCount64() - t->hold_started_ms >= 1000) {
    GhosttyTerminalModeConfig mode = { GHOSTTY_MODE_SYNCHRONIZED_OUTPUT, false };
    ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_MODE, &mode);
    // Programmatic mode changes do not invoke the render-hold callback.
    t->render_held = false;
  }
  info->render_held = t->render_held ? 1 : 0;
  __atomic_store_n(&t->wants_snapshot, t->render_held, __ATOMIC_RELAXED);
  const bool snapshot = t->render_held && t->snap_ready;
  if (t->render_held && !snapshot) {
    info->dirty = 0;
    info->dirty_rows = 0;
    unlock(t);
    return 0;
  }
  t->snap_ready = false;
  if (snapshot) {
    // The render state already holds the frame; search highlights keep their last spans.
    bar = t->snap_bar;
    info->alternate = t->snap_alternate;
    info->mouse_shape = t->snap_mouse_shape;
    unlock(t);
  } else {
    ghostty_render_state_begin_update(t->rs, t->term);
    ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &bar);
    info->alternate = alternate_active(t) ? 1 : 0;
    GhosttyMouseShape shape = GHOSTTY_MOUSE_SHAPE_TEXT;
    ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MOUSE_SHAPE, &shape);
    info->mouse_shape = (uint8_t)shape;
    uint32_t old_hash = t->span_hash;
    collect_spans(t, rows);
    if (t->span_hash != old_hash) force_all = 1; // highlights moved: repaint every row
    unlock(t);
    ghostty_render_state_end_update(t->rs);
  }
  info->scroll_total = bar.total;
  info->scroll_offset = bar.offset;
  info->scroll_len = bar.len;

  if (force_all) {
    GhosttyRenderStateDirty full = GHOSTTY_RENDER_STATE_DIRTY_FULL;
    ghostty_render_state_set(t->rs, GHOSTTY_RENDER_STATE_OPT_DIRTY, &full);
  }
  GhosttyRenderStateDirty dirty = GHOSTTY_RENDER_STATE_DIRTY_FALSE;
  ghostty_render_state_get(t->rs, GHOSTTY_RENDER_STATE_DATA_DIRTY, &dirty);
  info->dirty = (uint8_t)dirty;
  info->dirty_rows = 0;

  GhosttyRenderStateCursor cursor = GHOSTTY_INIT_SIZED(GhosttyRenderStateCursor);
  ghostty_render_state_get(t->rs, GHOSTTY_RENDER_STATE_DATA_CURSOR, &cursor);
  info->cursor_visible = cursor.visible && cursor.viewport_has_value;
  info->cursor_x = cursor.viewport_x;
  info->cursor_y = cursor.viewport_y;
  info->cursor_blinking = cursor.blinking;
  switch (cursor.visual_style) {
    case GHOSTTY_CURSOR_STYLE_BAR: info->cursor_style = 1; break;
    case GHOSTTY_CURSOR_STYLE_UNDERLINE: info->cursor_style = 2; break;
    case GHOSTTY_CURSOR_STYLE_BLOCK_HOLLOW: info->cursor_style = 3; break;
    default: info->cursor_style = 0; break;
  }

  GhosttyRenderStateColors colors = GHOSTTY_INIT_SIZED(GhosttyRenderStateColors);
  ghostty_render_state_get(t->rs, GHOSTTY_RENDER_STATE_DATA_COLORS, &colors);
  const uint32_t dfg = pack(colors.foreground), dbg = pack(colors.background);
  info->default_fg = dfg;
  info->default_bg = dbg;
  info->cursor_color = colors.cursor_has_value ? pack(colors.cursor) : dfg;
  if (dirty == GHOSTTY_RENDER_STATE_DIRTY_FALSE) return 0;

  if (t->grapheme_row_count != rows) {
    // A resize: the caller reads every row again, so nothing kept here is lost.
    free_grapheme_rows(t);
    t->grapheme_rows = calloc(rows, sizeof *t->grapheme_rows);
    if (t->grapheme_rows) t->grapheme_row_count = rows;
  }

  ghostty_render_state_get(t->rs, GHOSTTY_RENDER_STATE_DATA_ROW_ITERATOR, &t->it);
  uint16_t y = 0;
  int count = 0;
  while (ghostty_render_state_row_iterator_next_dirty(t->it, &y)) {
    if (y >= rows) continue;
    GhosttyRenderStateRowSelection sel = GHOSTTY_INIT_SIZED(GhosttyRenderStateRowSelection);
    bool has_sel = ghostty_render_state_row_get(t->it, GHOSTTY_RENDER_STATE_ROW_DATA_SELECTION, &sel) == GHOSTTY_SUCCESS;
    ghostty_render_state_row_get(t->it, GHOSTTY_RENDER_STATE_ROW_DATA_CELLS, &t->cells);
    RvtCell* row = out + (size_t)y * cols;
    RvtGraphemeRow* graphemes = y < t->grapheme_row_count ? &t->grapheme_rows[y] : NULL;
    if (graphemes) graphemes->count = graphemes->pool_len = 0;
    uint16_t x = 0;
    while (x < cols && ghostty_render_state_row_cells_next(t->cells)) {
      RvtCell* c = &row[x];
      GhosttyCell raw = 0;
      ghostty_render_state_row_cells_get(t->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_RAW, &raw);
      uint32_t cp = 0;
      ghostty_cell_get(raw, GHOSTTY_CELL_DATA_CODEPOINT, &cp);
      GhosttyCellWide wide = GHOSTTY_CELL_WIDE_NARROW;
      ghostty_cell_get(raw, GHOSTTY_CELL_DATA_WIDE, &wide);
      bool styled = false;
      ghostty_cell_get(raw, GHOSTTY_CELL_DATA_HAS_STYLING, &styled);
      GhosttyCellContentTag tag = GHOSTTY_CELL_CONTENT_CODEPOINT;
      ghostty_cell_get(raw, GHOSTTY_CELL_DATA_CONTENT_TAG, &tag);
      uint32_t glen = cp ? 1 : 0;
      if (tag == GHOSTTY_CELL_CONTENT_CODEPOINT_GRAPHEME) {
        // Copied with the cell, from the same snapshot, so the renderer never has to read
        // the live terminal (which may already hold newer output) to draw it.
        // Almost every cluster fits the stack buffer; a longer one (a pile of combining marks)
        // is read again into one of its own size, so no mark is dropped.
        uint32_t cps[RVT_MAX_GRAPHEME] = {0};
        uint32_t* all = cps;
        GhosttyCodepointBuffer buf = { cps, RVT_MAX_GRAPHEME, 0 };
        GhosttyResult r = ghostty_render_state_row_cells_get(t->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_BUF, &buf);
        if (r == GHOSTTY_OUT_OF_SPACE && buf.len <= UINT16_MAX && (all = malloc(buf.len * sizeof *all)) != NULL) {
          GhosttyCodepointBuffer big = { all, buf.len, 0 };
          r = ghostty_render_state_row_cells_get(t->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_BUF, &big);
          buf = big;
        } else if (!all) {
          all = cps;
        }
        glen = (uint32_t)buf.len;
        uint16_t kept = (uint16_t)(buf.len < buf.cap ? buf.len : buf.cap);
        if (r != GHOSTTY_SUCCESS || kept < 2 || !graphemes || !push_grapheme(graphemes, x, all, kept))
          glen = cp ? 1 : 0;
        if (all != cps) free(all);
      }

      uint32_t fg = dfg, bg = dbg, ul = RVT_UL_DEFAULT;
      uint16_t flags = 0;
      bool bg_default = true;
      if (styled) {
        GhosttyStyle st = {0};
        ghostty_render_state_row_cells_get(t->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_STYLE, &st);
        GhosttyStyleColor fg_color = st.fg_color;
        // Bold draws the first eight palette colors bright, xterm.js's default.
        if ((st.flags & GHOSTTY_STYLE_FLAG_BOLD) && fg_color.tag == GHOSTTY_STYLE_COLOR_PALETTE && fg_color.value.palette < 8)
          fg_color.value.palette += 8;
        fg = resolve(fg_color, &colors, dfg);
        bg_default = st.bg_color.tag == GHOSTTY_STYLE_COLOR_NONE;
        bg = resolve(st.bg_color, &colors, dbg);
        if (st.flags & GHOSTTY_STYLE_FLAG_BOLD) flags |= RVT_BOLD;
        if (st.flags & GHOSTTY_STYLE_FLAG_ITALIC) flags |= RVT_ITALIC;
        int underline = GHOSTTY_STYLE_UNDERLINE(st);
        if (underline) flags |= RVT_UNDERLINE | (uint16_t)((underline & 7) << RVT_UL_STYLE_SHIFT);
        if (st.flags & GHOSTTY_STYLE_FLAG_OVERLINE) flags |= RVT_OVERLINE;
        if (st.underline_color.tag != GHOSTTY_STYLE_COLOR_NONE) ul = resolve(st.underline_color, &colors, dfg);
        if (st.flags & GHOSTTY_STYLE_FLAG_STRIKETHROUGH) flags |= RVT_STRIKE;
        if (st.flags & GHOSTTY_STYLE_FLAG_FAINT) flags |= RVT_FAINT;
        if (st.flags & GHOSTTY_STYLE_FLAG_INVISIBLE) flags |= RVT_INVISIBLE;
        if (st.flags & GHOSTTY_STYLE_FLAG_INVERSE) { uint32_t s = fg; fg = bg; bg = s; bg_default = false; }
      } else if (tag == GHOSTTY_CELL_CONTENT_BG_COLOR_PALETTE || tag == GHOSTTY_CELL_CONTENT_BG_COLOR_RGB) {
        GhosttyColorRgb rgb;
        if (ghostty_render_state_row_cells_get(t->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_BG_COLOR, &rgb) == GHOSTTY_SUCCESS) {
          bg = pack(rgb);
          bg_default = false;
        }
      }
      if (bg_default) flags |= RVT_DEFAULT_BG;
      if (has_sel && x >= sel.start_x && x <= sel.end_x) flags |= RVT_SELECTED;
      c->cp = cp; c->fg = fg; c->bg = bg; c->flags = flags; c->wide = (uint8_t)wide; c->ul = ul;
      c->glen = (uint8_t)(glen > 255 ? 255 : glen);
      x++;
    }
    for (; x < cols; x++) {
      RvtCell* c = &row[x];
      memset(c, 0, sizeof *c);
      c->fg = dfg; c->bg = dbg; c->flags = RVT_DEFAULT_BG; c->ul = RVT_UL_DEFAULT;
      if (has_sel && x >= sel.start_x && x <= sel.end_x) c->flags |= RVT_SELECTED;
    }
    apply_spans(t, row, y, cols);
    dirty_rows[y] = 1;
    count++;
  }
  info->dirty_rows = (uint16_t)count;
  ghostty_render_state_clean(t->rs);
  return count;
}

RVT_API int rvt_read_frame(RvtTerm* t, RvtCell* out, uint16_t cols, uint16_t rows, uint8_t* dirty_rows,
                           int force_all, RvtFrameInfo* info) {
  if (!t || !out || !dirty_rows || !info) return 0;
  AcquireSRWLockExclusive(&t->rs_lock);
  int count = read_frame(t, out, cols, rows, dirty_rows, force_all, info);
  ReleaseSRWLockExclusive(&t->rs_lock);
  return count;
}

// The multi-codepoint grapheme of a cell as the last rvt_read_frame copied it: the text that
// matches the cells the caller holds. Takes only the snapshot lock, never the terminal lock,
// so drawing never waits on the parser. Returns the cluster's codepoint count, 0 for a cell
// without one (or one whose row the caller has not read since a resize); when that is more
// than cap, only cap were written and the caller asks again with room for all of them.
RVT_API int rvt_frame_graphemes(RvtTerm* t, uint16_t x, uint16_t y, uint32_t* out, int cap) {
  if (!t) return 0;
  int n = 0;
  AcquireSRWLockExclusive(&t->rs_lock);
  if (y < t->grapheme_row_count) {
    const RvtGraphemeRow* row = &t->grapheme_rows[y];
    for (uint32_t i = 0; i < row->count; i++) {
      if (row->items[i].x != x) continue;
      n = row->items[i].len;
      if (out && cap > 0)
        memcpy(out, row->pool + row->items[i].offset, (size_t)(n < cap ? n : cap) * sizeof *out);
      break;
    }
  }
  ReleaseSRWLockExclusive(&t->rs_lock);
  return n;
}

// OSC 8 hyperlink URI of one viewport cell. Returns its length in bytes: 0 when the cell has
// no hyperlink, -1 when the URI does not fit.
RVT_API int rvt_cell_hyperlink(RvtTerm* t, uint16_t x, uint16_t y, uint8_t* out, int cap) {
  if (!t || !out || cap <= 0) return 0;
  GhosttyGridRef ref = {0};
  GhosttyPoint pt = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = x, .y = y } } };
  int n = 0;
  lock(t);
  if (ghostty_terminal_grid_ref(t->term, pt, &ref) == GHOSTTY_SUCCESS) {
    size_t len = 0;
    GhosttyResult r = ghostty_grid_ref_hyperlink_uri(&ref, out, (size_t)cap, &len);
    n = r == GHOSTTY_SUCCESS ? (int)len : (len > 0 ? -1 : 0);
  }
  unlock(t);
  return n;
}

// ---- viewport -----------------------------------------------------------------------------

RVT_API void rvt_scroll(RvtTerm* t, int mode, intptr_t value) {
  if (!t) return;
  GhosttyTerminalScrollViewport s;
  memset(&s, 0, sizeof s);
  switch (mode) {
    case 0: s.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_TOP; break;
    case 1: s.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM; break;
    case 2: s.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_DELTA; s.value.delta = value; break;
    default: s.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_ROW; s.value.row = (size_t)value; break;
  }
  lock(t);
  ghostty_terminal_scroll_viewport(t->term, s);
  unlock(t);
}

RVT_API void rvt_reset(RvtTerm* t) {
  if (!t) return;
  lock(t);
  ghostty_terminal_reset(t->term);
  unlock(t);
}

// ---- keyboard -----------------------------------------------------------------------------

static GhosttyKey key_from_vk_ex(int vk, uint16_t scan_code, bool extended) {
  if (vk >= 'A' && vk <= 'Z') return (GhosttyKey)(GHOSTTY_KEY_A + (vk - 'A'));
  if (vk >= '0' && vk <= '9') return (GhosttyKey)(GHOSTTY_KEY_DIGIT_0 + (vk - '0'));
  if (vk >= 0x60 && vk <= 0x69) return (GhosttyKey)(GHOSTTY_KEY_NUMPAD_0 + (vk - 0x60));
  if (vk >= 0x70 && vk <= 0x87) return (GhosttyKey)(GHOSTTY_KEY_F1 + (vk - 0x70));
  switch (vk) {
    case 0x08: return GHOSTTY_KEY_BACKSPACE;
    case 0x09: return GHOSTTY_KEY_TAB;
    case 0x0C: return GHOSTTY_KEY_NUMPAD_CLEAR;
    case 0x0D: return extended ? GHOSTTY_KEY_NUMPAD_ENTER : GHOSTTY_KEY_ENTER;
    case 0x10: return scan_code == 0x36 ? GHOSTTY_KEY_SHIFT_RIGHT : GHOSTTY_KEY_SHIFT_LEFT;
    case 0x11: return extended ? GHOSTTY_KEY_CONTROL_RIGHT : GHOSTTY_KEY_CONTROL_LEFT;
    case 0x12: return extended ? GHOSTTY_KEY_ALT_RIGHT : GHOSTTY_KEY_ALT_LEFT;
    case 0x13: return GHOSTTY_KEY_PAUSE;
    case 0x14: return GHOSTTY_KEY_CAPS_LOCK;
    case 0x1B: return GHOSTTY_KEY_ESCAPE;
    case 0x20: return GHOSTTY_KEY_SPACE;
    case 0x21: return GHOSTTY_KEY_PAGE_UP;
    case 0x22: return GHOSTTY_KEY_PAGE_DOWN;
    case 0x23: return GHOSTTY_KEY_END;
    case 0x24: return GHOSTTY_KEY_HOME;
    case 0x25: return GHOSTTY_KEY_ARROW_LEFT;
    case 0x26: return GHOSTTY_KEY_ARROW_UP;
    case 0x27: return GHOSTTY_KEY_ARROW_RIGHT;
    case 0x28: return GHOSTTY_KEY_ARROW_DOWN;
    case 0x2C: return GHOSTTY_KEY_PRINT_SCREEN;
    case 0x2D: return GHOSTTY_KEY_INSERT;
    case 0x2E: return GHOSTTY_KEY_DELETE;
    case 0x5B: return GHOSTTY_KEY_META_LEFT;
    case 0x5C: return GHOSTTY_KEY_META_RIGHT;
    case 0x5D: return GHOSTTY_KEY_CONTEXT_MENU;
    case 0x6A: return GHOSTTY_KEY_NUMPAD_MULTIPLY;
    case 0x6B: return GHOSTTY_KEY_NUMPAD_ADD;
    case 0x6C: return GHOSTTY_KEY_NUMPAD_SEPARATOR;
    case 0x6D: return GHOSTTY_KEY_NUMPAD_SUBTRACT;
    case 0x6E: return GHOSTTY_KEY_NUMPAD_DECIMAL;
    case 0x6F: return GHOSTTY_KEY_NUMPAD_DIVIDE;
    case 0x90: return GHOSTTY_KEY_NUM_LOCK;
    case 0x91: return GHOSTTY_KEY_SCROLL_LOCK;
    case 0xA0: return GHOSTTY_KEY_SHIFT_LEFT;
    case 0xA1: return GHOSTTY_KEY_SHIFT_RIGHT;
    case 0xA2: return GHOSTTY_KEY_CONTROL_LEFT;
    case 0xA3: return GHOSTTY_KEY_CONTROL_RIGHT;
    case 0xA4: return GHOSTTY_KEY_ALT_LEFT;
    case 0xA5: return GHOSTTY_KEY_ALT_RIGHT;
    case 0xBA: return GHOSTTY_KEY_SEMICOLON;
    case 0xBB: return GHOSTTY_KEY_EQUAL;
    case 0xBC: return GHOSTTY_KEY_COMMA;
    case 0xBD: return GHOSTTY_KEY_MINUS;
    case 0xBE: return GHOSTTY_KEY_PERIOD;
    case 0xBF: return GHOSTTY_KEY_SLASH;
    case 0xC0: return GHOSTTY_KEY_BACKQUOTE;
    case 0xDB: return GHOSTTY_KEY_BRACKET_LEFT;
    case 0xDC: return GHOSTTY_KEY_BACKSLASH;
    case 0xDD: return GHOSTTY_KEY_BRACKET_RIGHT;
    case 0xDE: return GHOSTTY_KEY_QUOTE;
    case 0xE2: return GHOSTTY_KEY_INTL_BACKSLASH;
    default: return GHOSTTY_KEY_UNIDENTIFIED;
  }
}

static bool win32_mode_enabled_locked(RvtTerm* t) {
  GhosttyTerminalModeConfig mode = { GHOSTTY_MODE_WIN32_INPUT, false };
  return ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MODE, &mode) == GHOSTTY_SUCCESS && mode.value;
}

static bool win32_input_active_locked(RvtTerm* t) {
  if (!win32_mode_enabled_locked(t)) return false;
  uint8_t kitty = 0;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS, &kitty);
  if (kitty != 0) return false;
  bool mok2 = false;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MODIFY_OTHER_KEYS_STATE_2, &mok2);
  return !mok2;
}

// mods: GHOSTTY_MODS_* bitmask. action: 0 release, 1 press, 2 repeat. utf8 is the text the key
// produces without ctrl/alt (may be empty). Returns bytes written to out (0 when the key produces
// nothing), or -1 for an unmapped key.
RVT_API int rvt_encode_key(RvtTerm* t, int vk, int mods, int action, const char* utf8, size_t utf8_len,
                           uint32_t unshifted, uint8_t* out, size_t cap) {
  if (!t || !out || cap == 0) return 0;
  GhosttyKey key = key_from_vk_ex(vk, 0, false);
  if (key == GHOSTTY_KEY_UNIDENTIFIED) return -1;
  size_t written = 0;
  lock(t);
  ghostty_key_encoder_set_from_terminal(t->keys, t->term);
  ghostty_key_event_set_action(t->key, (GhosttyKeyAction)action);
  ghostty_key_event_set_key(t->key, key);
  ghostty_key_event_set_mods(t->key, (GhosttyMods)mods);
  ghostty_key_event_set_consumed_mods(t->key, 0);
  ghostty_key_event_set_utf8(t->key, (GhosttyString){ (const uint8_t*)utf8, utf8_len });
  ghostty_key_event_set_unshifted_codepoint(t->key, unshifted);
  ghostty_key_event_set_win32(t->key, (GhosttyKeyEventWin32){ 0 });
  GhosttyResult r = ghostty_key_encoder_encode(t->keys, t->key, out, cap, &written);
  ghostty_key_event_set_utf8(t->key, (GhosttyString){ NULL, 0 });
  unlock(t);
  return r == GHOSTTY_SUCCESS ? (int)written : 0;
}

// Encodes a key event with Windows key metadata (GhosttyKeyEventWin32). When force_win32 is 0,
// uses win32-input-mode only when mode 9001 is set and neither Kitty flags nor modifyOtherKeys
// state 2 have taken precedence, otherwise falling back to standard encoding. When force_win32
// is non-zero (used to pair releases with presses made before Kitty/modifyOtherKeys activated),
// encodes as win32-input-mode whenever mode 9001 is still set on the terminal, or returns 0
// when mode 9001 has been disabled. When used_win32 is non-null, writes 1 if win32-input-mode
// was used and 0 otherwise.
RVT_API int rvt_encode_key_win32(RvtTerm* t, int vk, uint16_t scan_code, int extended, int mods,
                                 int action, const char* utf8, size_t utf8_len, uint32_t unshifted,
                                 int has_unicode_char, uint16_t unicode_char, int force_win32,
                                 int* used_win32, uint8_t* out, size_t cap) {
  if (used_win32) *used_win32 = 0;
  if (!t || !out || cap == 0) return 0;
  GhosttyKey key = key_from_vk_ex(vk, scan_code, extended != 0);
  size_t written = 0;
  lock(t);
  bool win32_mode = force_win32 != 0 ? win32_mode_enabled_locked(t) : win32_input_active_locked(t);
  if (force_win32 != 0 && !win32_mode) {
    unlock(t);
    return 0;
  }
  if (!win32_mode && key == GHOSTTY_KEY_UNIDENTIFIED) {
    unlock(t);
    return -1;
  }
  ghostty_key_encoder_set_from_terminal(t->keys, t->term);
  if (win32_mode) {
    if (force_win32 != 0) {
      GhosttyKittyKeyFlags no_kitty = GHOSTTY_KITTY_KEY_DISABLED;
      bool no_mok2 = false;
      ghostty_key_encoder_set(t->keys, GHOSTTY_KEY_ENCODER_OPT_KITTY_FLAGS, &no_kitty);
      ghostty_key_encoder_set(t->keys, GHOSTTY_KEY_ENCODER_OPT_MODIFY_OTHER_KEYS_STATE_2, &no_mok2);
    }
    bool enabled = true;
    ghostty_key_encoder_set(t->keys, GHOSTTY_KEY_ENCODER_OPT_WIN32_INPUT, &enabled);
  }
  ghostty_key_event_set_action(t->key, (GhosttyKeyAction)action);
  ghostty_key_event_set_key(t->key, key);
  ghostty_key_event_set_mods(t->key, (GhosttyMods)mods);
  ghostty_key_event_set_consumed_mods(t->key, 0);
  ghostty_key_event_set_utf8(t->key, (GhosttyString){ (const uint8_t*)utf8, utf8_len });
  ghostty_key_event_set_unshifted_codepoint(t->key, unshifted);
  GhosttyKeyEventWin32 w32 = { 0 };
  if (win32_mode && vk > 0 && vk <= 0xFF) {
    w32.virtual_key = (uint16_t)vk;
    if (scan_code <= 0xFF) {
      w32.scan_code = scan_code;
      w32.extended = extended != 0;
    }
    w32.has_unicode_char = has_unicode_char != 0;
    w32.unicode_char = unicode_char;
  }
  ghostty_key_event_set_win32(t->key, w32);
  GhosttyResult r = ghostty_key_encoder_encode(t->keys, t->key, out, cap, &written);
  ghostty_key_event_set_utf8(t->key, (GhosttyString){ NULL, 0 });
  ghostty_key_event_set_win32(t->key, (GhosttyKeyEventWin32){ 0 });
  unlock(t);
  if (used_win32 && r == GHOSTTY_SUCCESS && win32_mode) *used_win32 = 1;
  return r == GHOSTTY_SUCCESS ? (int)written : 0;
}

// Kitty keyboard flags the running program enabled (0 = legacy encoding).
RVT_API int rvt_kitty_flags(RvtTerm* t) {
  if (!t) return 0;
  uint8_t flags = 0;
  lock(t);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_KITTY_KEYBOARD_FLAGS, &flags);
  unlock(t);
  return flags;
}

// 1 when the program enabled xterm modifyOtherKeys state 2 (CSI > 4 ; 2 m).
RVT_API int rvt_modify_other_keys_state_2(RvtTerm* t) {
  if (!t) return 0;
  bool enabled = false;
  lock(t);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MODIFY_OTHER_KEYS_STATE_2, &enabled);
  unlock(t);
  return enabled ? 1 : 0;
}

// 1 when mode 9001 (win32-input-mode) is set and neither Kitty keyboard flags nor
// modifyOtherKeys state 2 have taken precedence.
RVT_API int rvt_win32_input(RvtTerm* t) {
  if (!t) return 0;
  lock(t);
  bool active = win32_input_active_locked(t);
  unlock(t);
  return active ? 1 : 0;
}

// Focus in/out report (CSI I / CSI O) when the program enabled mode 1004; 0 otherwise.
RVT_API int rvt_focus(RvtTerm* t, int focused, uint8_t* out, size_t cap) {
  if (!t || !out || cap == 0) return 0;
  GhosttyTerminalModeConfig mode = { GHOSTTY_MODE_FOCUS_EVENT, false };
  size_t written = 0;
  lock(t);
  bool on = ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MODE, &mode) == GHOSTTY_SUCCESS && mode.value;
  unlock(t);
  if (on && ghostty_focus_encode(focused ? GHOSTTY_FOCUS_GAINED : GHOSTTY_FOCUS_LOST, out, cap, &written) != GHOSTTY_SUCCESS)
    written = 0;
  return (int)written;
}

// ---- mouse --------------------------------------------------------------------------------

RVT_API int rvt_mouse_tracking(RvtTerm* t) {
  if (!t) return 0;
  bool tracking = false;
  lock(t);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING, &tracking);
  unlock(t);
  return tracking ? 1 : 0;
}

// 1 when the program turned on bracketed paste (mode 2004): a pasted line break is then
// text for the program, not an Enter.
RVT_API int rvt_bracketed_paste(RvtTerm* t) {
  if (!t) return 0;
  GhosttyTerminalModeConfig query = { GHOSTTY_MODE_BRACKETED_PASTE, false };
  lock(t);
  GhosttyResult r = ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_MODE, &query);
  unlock(t);
  return r == GHOSTTY_SUCCESS && query.value ? 1 : 0;
}

// action: 0 press, 1 release, 2 motion. button: 0 none, 1 left, 2 right, 3 middle, 4/5 wheel.
// x/y are surface pixels. Returns bytes for the program (0 when it does not track this event).
RVT_API int rvt_encode_mouse(RvtTerm* t, int action, int button, int mods, float x, float y,
                             int any_button_pressed, uint8_t* out, size_t cap) {
  if (!t || !out || cap == 0) return 0;
  size_t written = 0;
  lock(t);
  ghostty_mouse_encoder_set_from_terminal(t->mouse, t->term);
  GhosttyMouseEncoderSize size = GHOSTTY_INIT_SIZED(GhosttyMouseEncoderSize);
  size.screen_width = t->screen_w; size.screen_height = t->screen_h;
  size.cell_width = t->cell_w; size.cell_height = t->cell_h;
  ghostty_mouse_encoder_set(t->mouse, GHOSTTY_MOUSE_ENCODER_OPT_SIZE, &size);
  bool pressed = any_button_pressed != 0;
  ghostty_mouse_encoder_set(t->mouse, GHOSTTY_MOUSE_ENCODER_OPT_ANY_BUTTON_PRESSED, &pressed);
  ghostty_mouse_event_set_action(t->mouse_event, (GhosttyMouseAction)action);
  if (button) ghostty_mouse_event_set_button(t->mouse_event, (GhosttyMouseButton)button);
  else ghostty_mouse_event_clear_button(t->mouse_event);
  ghostty_mouse_event_set_mods(t->mouse_event, (GhosttyMods)mods);
  GhosttyMousePosition pos = { x, y };
  ghostty_mouse_event_set_position(t->mouse_event, pos);
  GhosttyResult r = ghostty_mouse_encoder_encode(t->mouse, t->mouse_event, out, cap, &written);
  unlock(t);
  return r == GHOSTTY_SUCCESS ? (int)written : 0;
}

// ---- selection and clipboard --------------------------------------------------------------

// Selects from (x0, y0) to (x1, y1) inclusive, in viewport cells. Returns 0 on success.
RVT_API int rvt_select(RvtTerm* t, uint16_t x0, uint16_t y0, uint16_t x1, uint16_t y1) {
  if (!t) return -1;
  GhosttyGridRef a = {0}, b = {0};
  GhosttyPoint pa = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = x0, .y = y0 } } };
  GhosttyPoint pb = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = x1, .y = y1 } } };
  int rc = -1;
  lock(t);
  if (ghostty_terminal_grid_ref(t->term, pa, &a) == GHOSTTY_SUCCESS &&
      ghostty_terminal_grid_ref(t->term, pb, &b) == GHOSTTY_SUCCESS) {
    GhosttySelection sel = {0};
    sel.start = a;
    sel.end = b;
    sel.rectangle = false;
    rc = ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, &sel) == GHOSTTY_SUCCESS ? 0 : -1;
  }
  unlock(t);
  return rc;
}

// Selects everything selectable (scrollback included). Returns 0 on success.
RVT_API int rvt_select_all(RvtTerm* t) {
  if (!t) return -1;
  int rc = -1;
  lock(t);
  GhosttySelection sel = {0};
  if (ghostty_terminal_select_all(t->term, &sel) == GHOSTTY_SUCCESS)
    rc = ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, &sel) == GHOSTTY_SUCCESS ? 0 : -1;
  unlock(t);
  return rc;
}

RVT_API void rvt_select_clear(RvtTerm* t) {
  if (!t) return;
  lock(t);
  ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, NULL);
  unlock(t);
}

// Formats the terminal with a one-off formatter; NULL when the output is empty. Free with
// rvt_free_buffer. Call with the terminal lock held.
static uint8_t* format_alloc_locked(RvtTerm* t, GhosttyFormatterFormat emit, bool unwrap,
                                    GhosttyFormatterExtras extras, const GhosttySelection* sel, size_t* out_len) {
  uint8_t* buf = NULL;
  *out_len = 0;
  GhosttyFormatter f = NULL;
  if (ghostty_formatter_terminal_new(NULL, &f, t->term) != GHOSTTY_SUCCESS) return NULL;
  if (ghostty_formatter_set(f, GHOSTTY_FORMATTER_OPT_EMIT, &emit) != GHOSTTY_SUCCESS ||
      ghostty_formatter_set(f, GHOSTTY_FORMATTER_OPT_UNWRAP, &unwrap) != GHOSTTY_SUCCESS ||
      ghostty_formatter_set(f, GHOSTTY_FORMATTER_OPT_EXTRAS, &extras) != GHOSTTY_SUCCESS ||
      (sel && ghostty_formatter_set(f, GHOSTTY_FORMATTER_OPT_SELECTION, sel) != GHOSTTY_SUCCESS) ||
      ghostty_formatter_format_alloc(f, NULL, &buf, out_len) != GHOSTTY_SUCCESS) {
    buf = NULL;
    *out_len = 0;
  }
  ghostty_formatter_free(f);
  return buf;
}

// Plain text of the current selection; free with rvt_free_buffer. Returns NULL when empty.
RVT_API uint8_t* rvt_selection_text(RvtTerm* t, size_t* out_len) {
  if (out_len) *out_len = 0;
  if (!t || !out_len) return NULL;
  uint8_t* buf = NULL;
  *out_len = 0;
  lock(t);
  GhosttySelection sel = {0};
  if (ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SELECTION, &sel) == GHOSTTY_SUCCESS)
    buf = format_alloc_locked(t, GHOSTTY_FORMATTER_FORMAT_PLAIN, true, GHOSTTY_FORMATTER_EXTRAS_NONE, &sel, out_len);
  unlock_after_read(t, buf ? 0 : -1);
  return buf;
}

RVT_API void rvt_free_buffer(uint8_t* buf, size_t len) {
  if (buf) ghostty_free(NULL, buf, len);
}

// The whole active screen (history included) as VT text: styles, wraps, cursor, modes and
// scrolling region, ready to replay into a fresh terminal of the same size (rewind keyframes).
// Free with rvt_free_buffer.
RVT_API uint8_t* rvt_format_vt(RvtTerm* t, size_t* out_len) {
  if (out_len) *out_len = 0;
  if (!t || !out_len) return NULL;
  const GhosttyFormatterExtras extras =
      GHOSTTY_FORMATTER_EXTRA_MODES | GHOSTTY_FORMATTER_EXTRA_SCROLLING_REGION | GHOSTTY_FORMATTER_EXTRA_TABSTOPS |
      GHOSTTY_FORMATTER_EXTRA_CURSOR | GHOSTTY_FORMATTER_EXTRA_STYLE | GHOSTTY_FORMATTER_EXTRA_HYPERLINK |
      GHOSTTY_FORMATTER_EXTRA_CHARSETS;
  lock(t);
  uint8_t* buf = format_alloc_locked(t, GHOSTTY_FORMATTER_FORMAT_VT, true, extras, NULL, out_len);
  unlock_after_read(t, buf ? 0 : -1);
  return buf;
}

// ---- search ---------------------------------------------------------------------------------

// Sets (or with len 0 clears) the find needle. Matching is libghostty-vt's: byte-exact
// except ASCII letters, which compare case-insensitively.
RVT_API int rvt_search_set(RvtTerm* t, const uint8_t* needle, size_t len) {
  if (!t) return -1;
  int rc = 0;
  lock(t);
  if (!t->search && len > 0 && ghostty_search_new(NULL, &t->search, t->term) != GHOSTTY_SUCCESS) rc = -1;
  if (t->search) {
    GhosttyString s = { needle, len };
    ghostty_search_set(t->search, GHOSTTY_SEARCH_OPT_NEEDLE, len ? &s : NULL);
    if (len) ghostty_search_run(t->search);
  }
  t->searching = len > 0 && t->search != NULL;
  unlock_after_read(t, t->searching ? 0 : -1);
  return rc;
}

// direction: 1 toward older output (up), -1 toward newer. Scrolls the match into view.
RVT_API void rvt_search_step(RvtTerm* t, int direction) {
  if (!t) return;
  lock(t);
  if (t->searching) {
    if (direction > 0) ghostty_search_select_next(t->search);
    else ghostty_search_select_prev(t->search);
  }
  unlock(t);
}

// Match count and 1-based position of the selected match (0 when none is selected).
RVT_API void rvt_search_status(RvtTerm* t, size_t* total, size_t* current) {
  if (total) *total = 0;
  if (current) *current = 0;
  if (!t || !total || !current) return;
  lock(t);
  if (t->searching) {
    ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_TOTAL_MATCHES, total);
    size_t index = 0;
    if (ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_SELECTED_INDEX, &index) == GHOSTTY_SUCCESS)
      *current = index + 1;
  }
  unlock(t);
}

// ---- selection gestures -------------------------------------------------------------------

// kind: 0 press, 1 release, 2 drag, 3 autoscroll tick. (x, y) are surface pixels including
// the left padding; (vx, vy) the viewport cell under the pointer, already clamped to the
// grid. Click counting, word (double click) and line (triple click) selection, and
// granular drag extension are libghostty-vt's. Installs the resulting selection.
// Returns 1 when a selection was installed, 0 when the event produced none, -1 on error.
// *autoscroll receives 0 none, 1 up, 2 down; *clicks the click count; *dragged whether
// the gesture has dragged. flags: 1 rectangular (Alt+drag), 2 extend the current selection to
// this cell instead of starting a new one (Shift+click).
RVT_API int rvt_gesture(RvtTerm* t, int kind, double x, double y, uint16_t vx, uint16_t vy, uint64_t time_ns,
                        uint32_t padding_left, int flags, int* autoscroll, int* clicks, int* dragged) {
  static const GhosttySelectionGestureEventType types[4] = {
    GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_PRESS, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_RELEASE,
    GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_DRAG, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_AUTOSCROLL_TICK };
  if (autoscroll) *autoscroll = 0;
  if (clicks) *clicks = 0;
  if (dragged) *dragged = 0;
  if (!t || kind < 0 || kind > 3) return -1;
  int rc = -1;
  lock(t);
  if (!t->gesture && ghostty_selection_gesture_new(NULL, &t->gesture) != GHOSTTY_SUCCESS) goto done;
  if (!t->gesture_events[kind] &&
      ghostty_selection_gesture_event_new(NULL, &t->gesture_events[kind], types[kind]) != GHOSTTY_SUCCESS) goto done;
  GhosttySelectionGestureEvent ev = t->gesture_events[kind];

  GhosttyGridRef ref = {0};
  GhosttyPoint pt = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = vx, .y = vy } } };
  bool have_ref = ghostty_terminal_grid_ref(t->term, pt, &ref) == GHOSTTY_SUCCESS;
  GhosttySurfacePosition pos = { x, y };
  bool rectangle = (flags & 1) != 0;
  if (kind == 0 && (flags & 2) && have_ref) {
    GhosttySelection current = {0};
    if (ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SELECTION, &current) == GHOSTTY_SUCCESS) {
      current.end = ref;
      rc = ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, &current) == GHOSTTY_SUCCESS ? 1 : -1;
      if (autoscroll) *autoscroll = 0;
      if (clicks) *clicks = 1;
      if (dragged) *dragged = 1; // a changed selection: copy-on-select copies it
      unlock(t);
      return rc;
    }
  }
  GhosttySelectionGestureGeometry geo = { t->cell_w ? t->screen_w / t->cell_w : 1, t->cell_w ? t->cell_w : 1,
                                          padding_left, t->screen_h ? t->screen_h : 1 };
  if (kind == 0) {
    uint64_t interval = 500000000ull; // 500 ms, the Windows default double-click time
    double distance = 4;
    if (!have_ref) goto done;
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, &ref);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &pos);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_TIME_NS, &time_ns);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_INTERVAL_NS, &interval);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_DISTANCE, &distance);
  } else if (kind == 1) {
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, have_ref ? &ref : NULL);
  } else if (kind == 2) {
    if (!have_ref) goto done;
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, &ref);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &pos);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_GEOMETRY, &geo);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_RECTANGLE, &rectangle);
  } else {
    GhosttyPointCoordinate vp = { vx, vy };
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_VIEWPORT, &vp);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &pos);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_GEOMETRY, &geo);
    ghostty_selection_gesture_event_set(ev, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_RECTANGLE, &rectangle);
  }

  GhosttySelection sel = {0};
  GhosttyResult r = ghostty_selection_gesture_event(t->gesture, t->term, ev, &sel);
  if (r == GHOSTTY_SUCCESS) {
    rc = ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, &sel) == GHOSTTY_SUCCESS ? 1 : -1;
  } else if (r == GHOSTTY_NO_VALUE) {
    if (kind == 0) ghostty_terminal_set(t->term, GHOSTTY_TERMINAL_OPT_SELECTION, NULL); // a plain click clears
    rc = 0;
  }

  GhosttySelectionGestureAutoscroll as = GHOSTTY_SELECTION_GESTURE_AUTOSCROLL_NONE;
  uint8_t count = 0;
  bool drag = false;
  ghostty_selection_gesture_get(t->gesture, t->term, GHOSTTY_SELECTION_GESTURE_DATA_AUTOSCROLL, &as);
  ghostty_selection_gesture_get(t->gesture, t->term, GHOSTTY_SELECTION_GESTURE_DATA_CLICK_COUNT, &count);
  ghostty_selection_gesture_get(t->gesture, t->term, GHOSTTY_SELECTION_GESTURE_DATA_DRAGGED, &drag);
  if (autoscroll) *autoscroll = (int)as;
  if (clicks) *clicks = count;
  if (dragged) *dragged = drag ? 1 : 0;
done:
  unlock(t);
  return rc;
}

// ---- buffer access for the command tracker -------------------------------------------------

typedef struct {
  int32_t cursor_line;   // absolute
  int32_t cursor_x;
  int32_t viewport_top;  // absolute line at the top of the viewport
  int32_t total_lines;   // scrollback + active rows
  int32_t rows;
  int32_t cols;
  int32_t alternate;
} RvtBufferInfo;
_Static_assert(sizeof(RvtBufferInfo) == 28, "RvtBufferInfo layout must match GhosttyBufferInfo");

RVT_API void rvt_buffer_info(RvtTerm* t, RvtBufferInfo* out) {
  if (!out) return;
  memset(out, 0, sizeof *out);
  if (!t) return;
  GhosttyTerminalScrollbar bar = { 0 };
  uint16_t cols = 0, rows = 0, x = 0;
  size_t total = 0;
  lock(t);
  out->cursor_line = cursor_line(t, &x);
  out->cursor_x = x;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &bar);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_COLS, &cols);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_ROWS, &rows);
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_TOTAL_ROWS, &total);
  out->alternate = alternate_active(t) ? 1 : 0;
  unlock(t);
  out->viewport_top = (int32_t)bar.offset;
  out->total_lines = (int32_t)total;
  out->rows = rows;
  out->cols = cols;
}

// Text of one absolute line, trailing blanks trimmed (xterm's translateToString(true)).
// *wrapped: the line continues the one above (a soft wrap). Returns bytes written, -2 when
// the line does not fit in cap, or -1 when the line does not exist.
static int line_text_locked(RvtTerm* t, int32_t line, uint8_t* out, size_t cap, int* wrapped) {
  *wrapped = 0;
  if (line < 0) return -1;
  int rc = -1;
  uint16_t cols = 0;
  ghostty_terminal_get(t->term, GHOSTTY_TERMINAL_DATA_COLS, &cols);
  GhosttyGridRef a = {0}, b = {0};
  GhosttyPoint pa = { .tag = GHOSTTY_POINT_TAG_SCREEN, .value = { .coordinate = { .x = 0, .y = (uint32_t)line } } };
  GhosttyPoint pb = { .tag = GHOSTTY_POINT_TAG_SCREEN, .value = { .coordinate = { .x = (uint16_t)(cols ? cols - 1 : 0), .y = (uint32_t)line } } };
  if (cols && ghostty_terminal_grid_ref(t->term, pa, &a) == GHOSTTY_SUCCESS &&
      ghostty_terminal_grid_ref(t->term, pb, &b) == GHOSTTY_SUCCESS &&
      (t->line_formatter || ghostty_formatter_terminal_new(NULL, &t->line_formatter, t->term) == GHOSTTY_SUCCESS)) {
    GhosttyRow row = 0;
    if (ghostty_grid_ref_row(&a, &row) == GHOSTTY_SUCCESS) {
      bool cont = false;
      ghostty_row_get(row, GHOSTTY_ROW_DATA_WRAP_CONTINUATION, &cont);
      *wrapped = cont ? 1 : 0;
    }
    // The formatter's defaults are what a line needs: plain text, trimmed, rows not joined.
    GhosttySelection sel = {0};
    sel.start = a;
    sel.end = b;
    size_t written = 0;
    if (ghostty_formatter_set(t->line_formatter, GHOSTTY_FORMATTER_OPT_SELECTION, &sel) == GHOSTTY_SUCCESS) {
      GhosttyResult r = ghostty_formatter_format_buf(t->line_formatter, out, cap, &written);
      if (r == GHOSTTY_SUCCESS)
        rc = (int)written; // 0 for an empty line
      else if (r == GHOSTTY_OUT_OF_SPACE)
        rc = -2;
    }
    while (rc > 0 && (out[rc - 1] == '\n' || out[rc - 1] == '\r')) rc--;
  }
  return rc;
}

RVT_API int rvt_line_text(RvtTerm* t, int32_t line, uint8_t* out, size_t cap, int* wrapped) {
  if (wrapped) *wrapped = 0;
  if (!t || !out || !wrapped) return -1;
  lock(t);
  int rc = line_text_locked(t, line, out, cap, wrapped);
  unlock_after_read(t, line);
  return rc < 0 ? -1 : rc;
}

// Lines first..first+count-1 under one hold of the lock: a caller reading many lines (the
// overview index scanning the screen) would otherwise queue behind the parser once per line.
// Texts are packed into out; lengths[i] is line i's byte length, or -1 when it does not exist
// or did not fit in an empty buffer. Stops before a line that overflows the remaining space
// so the caller can retry it in a fresh buffer; returns the lines attempted.
RVT_API int rvt_lines_text(RvtTerm* t, int32_t first, int32_t count, uint8_t* out, size_t cap,
                           int32_t* lengths, uint8_t* wrapped) {
  if (!t || !out || !lengths || !wrapped || first < 0 || count <= 0) return 0;
  int done = 0;
  size_t used = 0;
  lock(t);
  for (; done < count && cap - used >= 1024; done++) {
    int w = 0;
    int rc = line_text_locked(t, first + done, out + used, cap - used, &w);
    if (rc == -2) {
      if (done > 0) break;
      rc = -1;
    }
    lengths[done] = rc;
    wrapped[done] = (uint8_t)w;
    if (rc > 0) used += (size_t)rc;
  }
  unlock_after_read(t, first);
  return done;
}

RVT_API uint32_t rvt_marker_new(RvtTerm* t, int32_t line) {
  if (!t) return 0;
  lock(t);
  uint32_t id = alternate_active(t) ? 0 : marker_new_locked(t, line);
  unlock(t);
  return id;
}

// Current absolute line of a marker, or -1 once its line has left the scrollback.
RVT_API int32_t rvt_marker_line(RvtTerm* t, uint32_t id) {
  if (!t) return -1;
  int32_t line = -1;
  lock(t);
  GhosttyTrackedGridRef ref = id > 0 && id <= t->marker_capacity ? t->markers[id - 1] : NULL;
  GhosttyPointCoordinate p;
  if (ref && ghostty_tracked_grid_ref_has_value(ref) &&
      ghostty_tracked_grid_ref_point(ref, GHOSTTY_POINT_TAG_SCREEN, &p) == GHOSTTY_SUCCESS)
    line = (int32_t)p.y;
  unlock(t);
  return line;
}

RVT_API void rvt_marker_free(RvtTerm* t, uint32_t id) {
  if (!t) return;
  lock(t);
  if (id > 0 && id <= t->marker_capacity) {
    if (t->markers[id - 1]) ghostty_tracked_grid_ref_free(t->markers[id - 1]);
    t->markers[id - 1] = NULL;
    t->marker_hint = id - 1;
  }
  unlock(t);
}

// Absolute lines of every find match (newest first, up to cap) for the ruler, and the
// selected match's line in *current (-1 when none). Returns the number written.
RVT_API int rvt_search_lines(RvtTerm* t, int32_t* out, int cap, int32_t* current) {
  if (current) *current = -1;
  if (!t || !out || !current || cap <= 0) return 0;
  int n = 0;
  lock(t);
  if (t->searching && t->search) {
    size_t needed = (size_t)cap;
    if (needed > t->search_buf_cap) {
      GhosttySelection* grown = (GhosttySelection*)realloc(t->search_buf, needed * sizeof(GhosttySelection));
      if (!grown) {
        unlock(t);
        return 0;
      }
      t->search_buf = grown;
      t->search_buf_cap = needed;
    }
    GhosttySelectionBuffer matches = { t->search_buf, needed, 0 };
    GhosttyResult r = ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_MATCHES, &matches);
    // More matches than fit leaves the buffer unfilled: no ticks rather than wrong ones.
    size_t count = r == GHOSTTY_SUCCESS ? matches.len : 0;
    for (size_t i = 0; i < count && n < cap; i++) {
      GhosttyPointCoordinate p;
      if (ghostty_terminal_point_from_grid_ref(t->term, &t->search_buf[i].start, GHOSTTY_POINT_TAG_SCREEN, &p) == GHOSTTY_SUCCESS)
        out[n++] = (int32_t)p.y;
    }
    GhosttySelection selected = {0};
    GhosttyPointCoordinate p;
    if (ghostty_search_get(t->search, GHOSTTY_SEARCH_DATA_SELECTED_MATCH, &selected) == GHOSTTY_SUCCESS &&
        ghostty_terminal_point_from_grid_ref(t->term, &selected.start, GHOSTTY_POINT_TAG_SCREEN, &p) == GHOSTTY_SUCCESS)
      *current = (int32_t)p.y;
  }
  unlock(t);
  return n;
}

typedef struct { const uint8_t* data; size_t len; } RvtPasteSource;

static bool paste_reader(void* user, GhosttyString mime, GhosttyWriter writer) {
  (void)mime;
  RvtPasteSource* src = (RvtPasteSource*)user;
  return writer.write(writer.userdata, src->data, src->len);
}

// Pastes UTF-8 text as user input: bracketed when the program enabled mode 2004, unsafe
// control bytes stripped. The encoded bytes arrive through RVT_EVENT_PTY.
RVT_API int rvt_paste(RvtTerm* t, const uint8_t* text, size_t len) {
  if (!t || (!text && len > 0)) return 0;
  RvtPasteSource src = { text, len };
  GhosttyString mime = { (const uint8_t*)"text/plain;charset=utf-8", 24 };
  GhosttyPaste paste = GHOSTTY_INIT_SIZED(GhosttyPaste);
  paste.location = GHOSTTY_CLIPBOARD_LOCATION_STANDARD;
  paste.source = GHOSTTY_PASTE_SOURCE_TEXT;
  paste.mimes = &mime;
  paste.mimes_len = 1;
  paste.reader.read = paste_reader;
  paste.reader.userdata = &src;
  paste.allow_unsafe = true;
  bool written = false;
  lock(t);
  GhosttyResult r = ghostty_terminal_paste(t->term, &paste, &written);
  unlock(t);
  return r == GHOSTTY_SUCCESS ? (written ? 1 : 0) : r;
}
