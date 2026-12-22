/*
 * ServerDesk FreeRDP shim (from spikes/RdpSpike).
 *
 * A narrow C API over FreeRDP 3 for P/Invoke: connect, software GDI framebuffer (BGRA32),
 * keyboard/mouse input and clipboard (cliprdr): text both ways, files both ways.
 *
 * Threads: sd_connect blocks the caller; afterwards an event-loop thread owns the session.
 * The framebuffer is guarded by `lock`; clipboard callbacks run on the cliprdr channel thread.
 * Callbacks into the host are raised on FreeRDP threads.
 */
#include <freerdp/freerdp.h>
#include <freerdp/client.h>
#include <freerdp/client/cmdline.h>
#include <freerdp/client/cliprdr.h>
#include <freerdp/client/client_cliprdr_file.h>
#include <freerdp/channels/cliprdr.h>
#include <freerdp/utils/cliprdr_utils.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/event.h>
#include <freerdp/settings.h>
#include <freerdp/input.h>
#include <winpr/clipboard.h>
#include <winpr/crypto.h>
#include <winpr/ssl.h>
#include <winpr/shell.h>
#include <winpr/synch.h>
#include <winpr/thread.h>
#include <winpr/string.h>
#include <winpr/user.h>

#include <errno.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>

#ifdef _WIN32
#include <direct.h>
#define SD_API __declspec(dllexport)
#define strtok_r strtok_s
#else
#include <dlfcn.h>
#define SD_API __attribute__((visibility("default")))
#endif
#define SD_CHUNK_SIZE (512u * 1024u)

static const char s_file_format_name[] = "FileGroupDescriptorW";
static const char s_uri_list_mime[] = "text/uri-list";

typedef void (*sd_frame_cb)(void* user, int x, int y, int w, int h);
typedef void (*sd_resize_cb)(void* user, int w, int h);
typedef void (*sd_disconnect_cb)(void* user, const char* reason);
typedef void (*sd_clipboard_cb)(void* user, const char* utf8);
/* paths: top-level downloaded items, '\n'-separated; NULL with error text on failure */
typedef void (*sd_files_cb)(void* user, const char* paths, const char* error);
typedef void (*sd_progress_cb)(void* user, unsigned long long done, unsigned long long total);
/* Returns non-zero to trust the server certificate for this session. Called on the connecting thread. */
typedef int (*sd_verify_cb)(void* user, const char* host, int port, const char* fingerprint, const char* subject);

typedef enum
{
	SD_OFFER_NONE,
	SD_OFFER_TEXT,
	SD_OFFER_FILES
} sd_offer;

/* Remote → local file download, driven by FileContents responses on the channel thread. */
typedef struct
{
	FILEDESCRIPTORW* files;
	UINT32 count;
	UINT32 index;
	UINT64 position;
	UINT64 total;
	UINT64 done;
	FILE* out;
	UINT32 stream_id;
	char root[1024];
} sd_download;

typedef struct
{
	rdpClientContext common; /* must be first: FreeRDP casts the context to rdpClientContext */

	void* user;
	sd_frame_cb on_frame;
	sd_resize_cb on_resize;
	sd_disconnect_cb on_disconnect;
	sd_clipboard_cb on_clipboard;
	sd_files_cb on_files;
	sd_progress_cb on_progress;
	sd_verify_cb on_verify;

	CRITICAL_SECTION lock; /* framebuffer and event processing */
	HANDLE stop_event;
	HANDLE thread;
	char fingerprint[256];

	CRITICAL_SECTION clip_lock; /* local offer */
	CliprdrClientContext* clip;
	CliprdrFileContext* file;
	wClipboard* system; /* winpr converter: text/uri-list → FileGroupDescriptorW */
	BOOL clip_ready;
	sd_offer offer;
	char* local_text;     /* UTF-8, when offer == SD_OFFER_TEXT */
	char* local_uri_list; /* file:// URIs, CRLF-separated, when offer == SD_OFFER_FILES */

	/* Channel-thread state */
	UINT32 requested_format; /* what our last ClientFormatDataRequest asked for */
	UINT32 remote_file_format;
	char download_dir[768];
	UINT32 download_counter;
	sd_download download;
} sd_context;

static sd_context* sd_from_clip(CliprdrClientContext* clip)
{
	return (sd_context*)cliprdr_file_context_get_context((CliprdrFileContext*)clip->custom);
}

/* ---------------------------------------------------------------------------------------------
 * Clipboard: announcing and serving local data
 * ------------------------------------------------------------------------------------------- */

static UINT sd_clip_send_format_list(sd_context* s)
{
	CLIPRDR_FORMAT formats[1] = { 0 };
	CLIPRDR_FORMAT_LIST list = { 0 };
	list.common.msgType = CB_FORMAT_LIST;

	EnterCriticalSection(&s->clip_lock);
	if (s->offer == SD_OFFER_TEXT)
	{
		formats[0].formatId = CF_UNICODETEXT;
		list.numFormats = 1;
	}
	else if (s->offer == SD_OFFER_FILES)
	{
		formats[0].formatId = ClipboardGetFormatId(s->system, s_file_format_name);
		formats[0].formatName = (char*)s_file_format_name;
		list.numFormats = 1;
	}
	LeaveCriticalSection(&s->clip_lock);
	list.formats = list.numFormats ? formats : NULL;

	UINT rc = cliprdr_file_context_notify_new_client_format_list(s->file);
	if (rc != CHANNEL_RC_OK)
		return rc;
	return s->clip->ClientFormatList(s->clip, &list);
}

static UINT sd_clip_monitor_ready(CliprdrClientContext* clip, const CLIPRDR_MONITOR_READY* ready)
{
	WINPR_UNUSED(ready);
	sd_context* s = sd_from_clip(clip);

	CLIPRDR_GENERAL_CAPABILITY_SET general = { 0 };
	general.capabilitySetType = CB_CAPSTYPE_GENERAL;
	general.capabilitySetLength = CB_CAPSTYPE_GENERAL_LEN;
	general.version = CB_CAPS_VERSION_2;
	general.generalFlags = CB_USE_LONG_FORMAT_NAMES | cliprdr_file_context_current_flags(s->file);

	CLIPRDR_CAPABILITIES caps = { 0 };
	caps.cCapabilitiesSets = 1;
	caps.capabilitySets = (CLIPRDR_CAPABILITY_SET*)&general;

	UINT rc = clip->ClientCapabilities(clip, &caps);
	if (rc != CHANNEL_RC_OK)
		return rc;

	s->clip_ready = TRUE;
	return sd_clip_send_format_list(s);
}

static UINT sd_clip_server_capabilities(CliprdrClientContext* clip, const CLIPRDR_CAPABILITIES* caps)
{
	sd_context* s = sd_from_clip(clip);
	if (!cliprdr_file_context_remote_set_flags(s->file, 0))
		return ERROR_INTERNAL_ERROR;

	const BYTE* ptr = (const BYTE*)caps->capabilitySets;
	for (UINT32 i = 0; i < caps->cCapabilitiesSets; i++)
	{
		const CLIPRDR_CAPABILITY_SET* set = (const CLIPRDR_CAPABILITY_SET*)ptr;
		if (set->capabilitySetType == CB_CAPSTYPE_GENERAL)
		{
			const CLIPRDR_GENERAL_CAPABILITY_SET* general = (const CLIPRDR_GENERAL_CAPABILITY_SET*)set;
			if (!cliprdr_file_context_remote_set_flags(s->file, general->generalFlags))
				return ERROR_INTERNAL_ERROR;
		}
		ptr += set->capabilitySetLength;
	}
	return CHANNEL_RC_OK;
}

static UINT sd_clip_server_format_data_request(CliprdrClientContext* clip,
                                               const CLIPRDR_FORMAT_DATA_REQUEST* request)
{
	sd_context* s = sd_from_clip(clip);
	CLIPRDR_FORMAT_DATA_RESPONSE response = { 0 };
	response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_FAIL;
	BYTE* data = NULL;

	EnterCriticalSection(&s->clip_lock);
	if (request->requestedFormatId == CF_UNICODETEXT && s->offer == SD_OFFER_TEXT && s->local_text)
	{
		size_t chars = 0;
		WCHAR* wide = ConvertUtf8ToWCharAlloc(s->local_text, &chars);
		if (wide)
		{
			data = (BYTE*)wide;
			response.common.dataLen = (UINT32)((chars + 1) * sizeof(WCHAR)); /* include terminator */
		}
	}
	else if (request->requestedFormatId == ClipboardGetFormatId(s->system, s_file_format_name) &&
	         s->offer == SD_OFFER_FILES && s->local_uri_list)
	{
		/* Same path as the SDL client: register the local files with the file context (which
		 * then answers FileContents requests), let winpr turn the URI list into descriptors. */
		const size_t len = strlen(s->local_uri_list);
		if (cliprdr_file_context_update_client_data(s->file, s->local_uri_list, len))
		{
			ClipboardLock(s->system);
			UINT32 descriptor_bytes = 0;
			FILEDESCRIPTORW* descriptors = NULL;
			if (ClipboardSetData(s->system, ClipboardGetFormatId(s->system, s_uri_list_mime),
			                     s->local_uri_list, (UINT32)len))
				descriptors = (FILEDESCRIPTORW*)ClipboardGetData(
				    s->system, ClipboardGetFormatId(s->system, s_file_format_name), &descriptor_bytes);
			ClipboardEmpty(s->system);
			ClipboardUnlock(s->system);

			if (descriptors)
			{
				UINT32 size = 0;
				if (cliprdr_serialize_file_list_ex(cliprdr_file_context_remote_get_flags(s->file),
				                                   descriptors,
				                                   descriptor_bytes / sizeof(FILEDESCRIPTORW), &data,
				                                   &size) == CHANNEL_RC_OK)
					response.common.dataLen = size;
				free(descriptors);
			}
		}
	}
	LeaveCriticalSection(&s->clip_lock);

	if (data)
	{
		response.common.msgFlags = CB_RESPONSE_OK;
		response.requestedFormatData = data;
	}
	UINT rc = clip->ClientFormatDataResponse(clip, &response);
	free(data);
	return rc;
}

/* ---------------------------------------------------------------------------------------------
 * Clipboard: receiving remote data
 * ------------------------------------------------------------------------------------------- */

static UINT sd_clip_request(sd_context* s, UINT32 format)
{
	CLIPRDR_FORMAT_DATA_REQUEST request = { 0 };
	request.common.msgType = CB_FORMAT_DATA_REQUEST;
	request.requestedFormatId = format;
	s->requested_format = format;
	return s->clip->ClientFormatDataRequest(s->clip, &request);
}

static UINT sd_clip_server_format_list(CliprdrClientContext* clip, const CLIPRDR_FORMAT_LIST* list)
{
	sd_context* s = sd_from_clip(clip);

	UINT rc = cliprdr_file_context_notify_new_server_format_list(s->file);
	if (rc != CHANNEL_RC_OK)
		return rc;

	/* The remote clipboard replaced ours: stop offering local data. */
	EnterCriticalSection(&s->clip_lock);
	s->offer = SD_OFFER_NONE;
	LeaveCriticalSection(&s->clip_lock);

	CLIPRDR_FORMAT_LIST_RESPONSE response = { 0 };
	response.common.msgType = CB_FORMAT_LIST_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_OK;
	rc = clip->ClientFormatListResponse(clip, &response);
	if (rc != CHANNEL_RC_OK)
		return rc;

	/* Files win over text: Explorer also offers file names as text. Both are fetched eagerly. */
	s->remote_file_format = 0;
	BOOL has_text = FALSE;
	for (UINT32 i = 0; i < list->numFormats; i++)
	{
		const CLIPRDR_FORMAT* format = &list->formats[i];
		if (format->formatName && strcmp(format->formatName, s_file_format_name) == 0)
			s->remote_file_format = format->formatId;
		else if (format->formatId == CF_UNICODETEXT)
			has_text = TRUE;
	}

	if (s->remote_file_format)
		return sd_clip_request(s, s->remote_file_format);
	if (has_text)
		return sd_clip_request(s, CF_UNICODETEXT);
	return CHANNEL_RC_OK;
}

static UINT sd_clip_server_format_list_response(CliprdrClientContext* clip,
                                                const CLIPRDR_FORMAT_LIST_RESPONSE* response)
{
	WINPR_UNUSED(clip);
	WINPR_UNUSED(response);
	return CHANNEL_RC_OK;
}

static void sd_download_reset(sd_download* d)
{
	if (d->out)
		fclose(d->out);
	free(d->files);
	memset(d, 0, sizeof(*d));
}

static void sd_download_fail(sd_context* s, const char* error)
{
	sd_download_reset(&s->download);
	if (s->on_files)
		s->on_files(s->user, NULL, error);
}

/* Paths are UTF-8; Windows needs the wide-character calls for anything outside the ANSI code page. */
static int sd_mkdir(const char* path)
{
#ifdef _WIN32
	WCHAR* wide = ConvertUtf8ToWCharAlloc(path, NULL);
	if (!wide)
		return -1;
	const int rc = _wmkdir(wide);
	free(wide);
	return rc;
#else
	return mkdir(path, 0700);
#endif
}

static FILE* sd_fopen_write(const char* path)
{
#ifdef _WIN32
	WCHAR* wide = ConvertUtf8ToWCharAlloc(path, NULL);
	if (!wide)
		return NULL;
	FILE* file = _wfopen(wide, L"wb");
	free(wide);
	return file;
#else
	return fopen(path, "wb");
#endif
}

/* One remote path component that is safe on every platform: not empty, "." or "..", no '/', ':'
 * or control characters, no characters Windows forbids, no trailing dot or space (Windows strips
 * them) and not a Windows device name (CON, NUL, COM1, …), which would open a device. */
static BOOL sd_component_ok(const char* part)
{
	static const char* const devices[] = { "CON", "PRN", "AUX", "NUL", "COM", "LPT" };
	const size_t len = strlen(part);
	if (len == 0 || strcmp(part, ".") == 0 || strcmp(part, "..") == 0)
		return FALSE;
	if (part[len - 1] == '.' || part[len - 1] == ' ')
		return FALSE;
	for (const char* c = part; *c; c++)
		if ((unsigned char)*c < 0x20 || strchr("/:<>\"|?*", *c))
			return FALSE;
	for (size_t i = 0; i < ARRAYSIZE(devices); i++)
	{
		const size_t n = strlen(devices[i]);
		if (_strnicmp(part, devices[i], n) != 0)
			continue;
		const char* rest = part + n;
		if (i >= 4 && *rest >= '0' && *rest <= '9')
			rest++; /* COM1–COM9, LPT1–LPT9 */
		if (*rest == '\0' || *rest == '.')
			return FALSE; /* "NUL" and "NUL.txt" both open the device */
	}
	return TRUE;
}

/* Builds root/<components> from a remote "dir\\file" name. Remote names are untrusted: empty,
 * absolute paths and unsafe components (see sd_component_ok) are rejected so the server cannot
 * write outside the download folder or open a device. */
static BOOL sd_download_path(const sd_download* d, const FILEDESCRIPTORW* fd, char* out, size_t out_len)
{
	char* name = ConvertWCharNToUtf8Alloc(fd->cFileName, ARRAYSIZE(fd->cFileName), NULL);
	if (!name)
		return FALSE;

	BOOL ok = name[0] != '\0' && name[0] != '\\';
	int written = snprintf(out, out_len, "%s", d->root);
	char* save = NULL;
	for (char* part = strtok_r(name, "\\", &save); ok && part; part = strtok_r(NULL, "\\", &save))
	{
		if (!sd_component_ok(part))
			ok = FALSE;
		else
			written += snprintf(out + written, out_len - (size_t)written, "/%s", part);
		if (written <= 0 || (size_t)written >= out_len)
			ok = FALSE;
	}
	free(name);
	return ok;
}

static BOOL sd_is_directory(const FILEDESCRIPTORW* fd)
{
	return (fd->dwFlags & FD_ATTRIBUTES) && (fd->dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY);
}

static UINT64 sd_file_size(const FILEDESCRIPTORW* fd)
{
	return ((UINT64)fd->nFileSizeHigh << 32) | fd->nFileSizeLow;
}

static UINT sd_download_request_chunk(sd_context* s)
{
	sd_download* d = &s->download;
	const UINT64 remaining = sd_file_size(&d->files[d->index]) - d->position;
	CLIPRDR_FILE_CONTENTS_REQUEST request = { 0 };
	request.common.msgType = CB_FILECONTENTS_REQUEST;
	request.streamId = ++d->stream_id;
	request.listIndex = d->index;
	request.dwFlags = FILECONTENTS_RANGE;
	request.nPositionLow = (UINT32)(d->position & 0xFFFFFFFF);
	request.nPositionHigh = (UINT32)(d->position >> 32);
	request.cbRequested = remaining < SD_CHUNK_SIZE ? (UINT32)remaining : SD_CHUNK_SIZE;
	return s->clip->ClientFileContentsRequest(s->clip, &request);
}

/* Moves to the next file that needs data, creating directories and empty files on the way. */
static UINT sd_download_next(sd_context* s)
{
	sd_download* d = &s->download;
	char path[1400];

	for (; d->index < d->count; d->index++)
	{
		const FILEDESCRIPTORW* fd = &d->files[d->index];
		if (!sd_download_path(d, fd, path, sizeof(path)))
		{
			sd_download_fail(s, "Sunucudan geçersiz dosya adı geldi");
			return CHANNEL_RC_OK;
		}

		if (sd_is_directory(fd))
		{
			if (sd_mkdir(path) != 0 && errno != EEXIST)
			{
				sd_download_fail(s, "Klasör oluşturulamadı");
				return CHANNEL_RC_OK;
			}
			continue;
		}

		d->out = sd_fopen_write(path);
		if (!d->out)
		{
			sd_download_fail(s, "Dosya oluşturulamadı");
			return CHANNEL_RC_OK;
		}
		d->position = 0;
		if (sd_file_size(fd) == 0)
		{
			fclose(d->out);
			d->out = NULL;
			continue;
		}
		return sd_download_request_chunk(s);
	}

	/* Done: report the top-level items (names without a backslash). */
	size_t cap = 1;
	for (UINT32 i = 0; i < d->count; i++)
		cap += strlen(d->root) + 2 + ARRAYSIZE(d->files[i].cFileName) * 4;
	char* paths = calloc(cap, 1);
	if (!paths)
	{
		sd_download_fail(s, "Bellek yetersiz");
		return CHANNEL_RC_OK;
	}
	for (UINT32 i = 0; i < d->count; i++)
	{
		if (winpr_wcsnchr(d->files[i].cFileName, ARRAYSIZE(d->files[i].cFileName), L'\\'))
			continue;
		if (sd_download_path(d, &d->files[i], path, sizeof(path)))
		{
			strcat(paths, path);
			strcat(paths, "\n");
		}
	}
	if (s->on_files)
		s->on_files(s->user, paths, NULL);
	free(paths);
	sd_download_reset(d);
	return CHANNEL_RC_OK;
}

static UINT sd_download_start(sd_context* s, const BYTE* data, UINT32 length)
{
	sd_download* d = &s->download;
	sd_download_reset(d);

	if (s->download_dir[0] == '\0')
	{
		sd_download_fail(s, "İndirme klasörü ayarlanmadı");
		return CHANNEL_RC_OK;
	}
	if (cliprdr_parse_file_list(data, length, &d->files, &d->count) != CHANNEL_RC_OK || d->count == 0)
	{
		sd_download_fail(s, "Dosya listesi çözümlenemedi");
		return CHANNEL_RC_OK;
	}

	snprintf(d->root, sizeof(d->root), "%s/clip-%u", s->download_dir, ++s->download_counter);
	if (sd_mkdir(d->root) != 0 && errno != EEXIST)
	{
		sd_download_fail(s, "İndirme klasörü oluşturulamadı");
		return CHANNEL_RC_OK;
	}

	for (UINT32 i = 0; i < d->count; i++)
		if (!sd_is_directory(&d->files[i]))
			d->total += sd_file_size(&d->files[i]);
	if (s->on_progress)
		s->on_progress(s->user, 0, d->total);

	return sd_download_next(s);
}

static UINT sd_clip_server_file_contents_response(CliprdrClientContext* clip,
                                                  const CLIPRDR_FILE_CONTENTS_RESPONSE* response)
{
	sd_context* s = sd_from_clip(clip);
	sd_download* d = &s->download;
	if (!d->files || !d->out || response->streamId != d->stream_id)
		return CHANNEL_RC_OK;

	if (!(response->common.msgFlags & CB_RESPONSE_OK))
	{
		sd_download_fail(s, "Sunucu dosya içeriğini vermedi");
		return CHANNEL_RC_OK;
	}

	if (response->cbRequested > 0 &&
	    fwrite(response->requestedData, 1, response->cbRequested, d->out) != response->cbRequested)
	{
		sd_download_fail(s, "Dosya yazılamadı");
		return CHANNEL_RC_OK;
	}
	d->position += response->cbRequested;
	d->done += response->cbRequested;
	if (s->on_progress)
		s->on_progress(s->user, d->done, d->total);

	if (response->cbRequested > 0 && d->position < sd_file_size(&d->files[d->index]))
		return sd_download_request_chunk(s);

	fclose(d->out);
	d->out = NULL;
	d->index++;
	return sd_download_next(s);
}

static UINT sd_clip_server_format_data_response(CliprdrClientContext* clip,
                                                const CLIPRDR_FORMAT_DATA_RESPONSE* response)
{
	sd_context* s = sd_from_clip(clip);
	const UINT32 requested = s->requested_format;
	s->requested_format = 0;
	if (!(response->common.msgFlags & CB_RESPONSE_OK) || !response->requestedFormatData)
		return CHANNEL_RC_OK;

	if (requested != 0 && requested == s->remote_file_format)
		return sd_download_start(s, response->requestedFormatData, response->common.dataLen);

	if (requested == CF_UNICODETEXT)
	{
		size_t wchars = response->common.dataLen / sizeof(WCHAR);
		char* utf8 = ConvertWCharNToUtf8Alloc((const WCHAR*)response->requestedFormatData, wchars, NULL);
		if (utf8)
		{
			if (s->on_clipboard)
				s->on_clipboard(s->user, utf8);
			free(utf8);
		}
	}
	return CHANNEL_RC_OK;
}

/* ---------------------------------------------------------------------------------------------
 * Channel wiring
 * ------------------------------------------------------------------------------------------- */

static void sd_on_channel_connected(void* context, const ChannelConnectedEventArgs* e)
{
	sd_context* s = (sd_context*)context;
	if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
	{
		CliprdrClientContext* clip = (CliprdrClientContext*)e->pInterface;
		clip->MonitorReady = sd_clip_monitor_ready;
		clip->ServerCapabilities = sd_clip_server_capabilities;
		clip->ServerFormatList = sd_clip_server_format_list;
		clip->ServerFormatListResponse = sd_clip_server_format_list_response;
		clip->ServerFormatDataRequest = sd_clip_server_format_data_request;
		clip->ServerFormatDataResponse = sd_clip_server_format_data_response;
		/* Sets clip->custom to the file context and serves local files to FileContents requests. */
		if (!cliprdr_file_context_init(s->file, clip))
			return;
		/* Without FUSE (macOS) the file context does not consume responses: downloads are ours. */
		clip->ServerFileContentsResponse = sd_clip_server_file_contents_response;
		s->clip = clip;
		return;
	}
	/* Graphics pipeline, rdpei, etc. are wired by the common client handler. */
	freerdp_client_OnChannelConnectedEventHandler(context, e);
}

static void sd_on_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e)
{
	sd_context* s = (sd_context*)context;
	if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
	{
		s->clip_ready = FALSE;
		if (s->clip)
			cliprdr_file_context_uninit(s->file, s->clip);
		s->clip = NULL;
		sd_download_reset(&s->download);
		return;
	}
	freerdp_client_OnChannelDisconnectedEventHandler(context, e);
}

/* ---------------------------------------------------------------------------------------------
 * Connection callbacks
 * ------------------------------------------------------------------------------------------- */

static BOOL sd_end_paint(rdpContext* context)
{
	sd_context* s = (sd_context*)context;
	rdpGdi* gdi = context->gdi;
	if (!gdi || !gdi->primary || !gdi->primary->hdc || !gdi->primary->hdc->hwnd)
		return TRUE;

	HGDI_WND hwnd = gdi->primary->hdc->hwnd;
	if (!hwnd->invalid || hwnd->invalid->null)
		return TRUE;

	int x = hwnd->invalid->x, y = hwnd->invalid->y, w = hwnd->invalid->w, h = hwnd->invalid->h;
	hwnd->invalid->null = TRUE;
	hwnd->ninvalid = 0;

	if (s->on_frame && w > 0 && h > 0)
		s->on_frame(s->user, x, y, w, h);
	return TRUE;
}

static BOOL sd_desktop_resize(rdpContext* context)
{
	sd_context* s = (sd_context*)context;
	rdpSettings* settings = context->settings;
	UINT32 w = freerdp_settings_get_uint32(settings, FreeRDP_DesktopWidth);
	UINT32 h = freerdp_settings_get_uint32(settings, FreeRDP_DesktopHeight);
	if (!gdi_resize(context->gdi, w, h))
		return FALSE;
	if (s->on_resize)
		s->on_resize(s->user, (int)w, (int)h);
	return TRUE;
}

static BOOL sd_pre_connect(freerdp* instance)
{
	rdpContext* context = instance->context;
	rdpSettings* settings = context->settings;

	if (!freerdp_settings_set_uint32(settings, FreeRDP_OsMajorType, OSMAJORTYPE_MACINTOSH))
		return FALSE;

	if (PubSub_SubscribeChannelConnected(context->pubSub, sd_on_channel_connected) < 0)
		return FALSE;
	if (PubSub_SubscribeChannelDisconnected(context->pubSub, sd_on_channel_disconnected) < 0)
		return FALSE;
	return TRUE;
}

static BOOL sd_load_channels(freerdp* instance)
{
	return freerdp_client_load_addins(instance->context->channels, instance->context->settings);
}

static BOOL sd_post_connect(freerdp* instance)
{
	if (!gdi_init(instance, PIXEL_FORMAT_BGRA32))
		return FALSE;

	instance->context->update->EndPaint = sd_end_paint;
	instance->context->update->DesktopResize = sd_desktop_resize;
	return TRUE;
}

static void sd_post_disconnect(freerdp* instance)
{
	gdi_free(instance);
}

/* Credentials are set before connecting; never prompt. */
static BOOL sd_authenticate(freerdp* instance, char** username, char** password, char** domain,
                            rdp_auth_reason reason)
{
	WINPR_UNUSED(instance);
	WINPR_UNUSED(username);
	WINPR_UNUSED(password);
	WINPR_UNUSED(domain);
	WINPR_UNUSED(reason);
	return TRUE;
}

/* The host decides (vault known-hosts, user prompt). FreeRDP's own known_hosts file is not used:
 * returning 2 accepts for this session only, 0 rejects. No callback means reject. */
static DWORD sd_verify_certificate(freerdp* instance, const char* host, UINT16 port,
                                   const char* common_name, const char* subject, const char* issuer,
                                   const char* fingerprint, DWORD flags)
{
	WINPR_UNUSED(common_name);
	WINPR_UNUSED(issuer);
	sd_context* s = (sd_context*)instance->context;
	if (!fingerprint || (flags & VERIFY_CERT_FLAG_FP_IS_PEM))
		return 0;
	snprintf(s->fingerprint, sizeof(s->fingerprint), "%s", fingerprint);
	if (!s->on_verify)
		return 0;
	return s->on_verify(s->user, host ? host : "", (int)port, fingerprint, subject ? subject : "") ? 2 : 0;
}

static DWORD sd_verify_changed_certificate(freerdp* instance, const char* host, UINT16 port,
                                           const char* common_name, const char* subject,
                                           const char* issuer, const char* fingerprint,
                                           const char* old_subject, const char* old_issuer,
                                           const char* old_fingerprint, DWORD flags)
{
	WINPR_UNUSED(old_subject);
	WINPR_UNUSED(old_issuer);
	WINPR_UNUSED(old_fingerprint);
	return sd_verify_certificate(instance, host, port, common_name, subject, issuer, fingerprint, flags);
}

static BOOL sd_client_new(freerdp* instance, rdpContext* context)
{
	sd_context* s = (sd_context*)context;
	instance->PreConnect = sd_pre_connect;
	instance->LoadChannels = sd_load_channels;
	instance->PostConnect = sd_post_connect;
	instance->PostDisconnect = sd_post_disconnect;
	instance->AuthenticateEx = sd_authenticate;
	instance->VerifyCertificateEx = sd_verify_certificate;
	instance->VerifyChangedCertificateEx = sd_verify_changed_certificate;

	InitializeCriticalSection(&s->lock);
	InitializeCriticalSection(&s->clip_lock);
	s->stop_event = CreateEvent(NULL, TRUE, FALSE, NULL);
	s->file = cliprdr_file_context_new(s);
	s->system = ClipboardCreate();
	/* Without this the file context advertises no file capabilities and the server never offers
	 * or requests files (cliprdr_file_context_current_flags returns 0). */
	return s->stop_event && s->file && s->system && cliprdr_file_context_set_locally_available(s->file, TRUE);
}

static void sd_client_free(freerdp* instance, rdpContext* context)
{
	WINPR_UNUSED(instance);
	sd_context* s = (sd_context*)context;
	sd_download_reset(&s->download);
	if (s->stop_event)
		CloseHandle(s->stop_event);
	cliprdr_file_context_free(s->file);
	ClipboardDestroy(s->system);
	DeleteCriticalSection(&s->lock);
	DeleteCriticalSection(&s->clip_lock);
	free(s->local_text);
	free(s->local_uri_list);
}

static int sd_client_start(rdpContext* context)
{
	WINPR_UNUSED(context);
	return 0;
}

static int sd_client_stop(rdpContext* context)
{
	WINPR_UNUSED(context);
	return 0;
}

/* ---------------------------------------------------------------------------------------------
 * Event loop
 * ------------------------------------------------------------------------------------------- */

static DWORD WINAPI sd_loop(LPVOID arg)
{
	sd_context* s = (sd_context*)arg;
	rdpContext* context = &s->common.context;
	char reason[256] = "Oturum kapandı";

	while (!freerdp_shall_disconnect_context(context))
	{
		HANDLE handles[MAXIMUM_WAIT_OBJECTS] = { 0 };
		DWORD count = freerdp_get_event_handles(context, handles, ARRAYSIZE(handles) - 1);
		if (count == 0)
		{
			snprintf(reason, sizeof(reason), "freerdp_get_event_handles başarısız");
			break;
		}
		handles[count++] = s->stop_event;

		DWORD status = WaitForMultipleObjects(count, handles, FALSE, 100);
		if (status == WAIT_FAILED)
		{
			snprintf(reason, sizeof(reason), "WaitForMultipleObjects başarısız");
			break;
		}
		if (WaitForSingleObject(s->stop_event, 0) == WAIT_OBJECT_0)
		{
			snprintf(reason, sizeof(reason), "Bağlantı kesildi");
			break;
		}

		EnterCriticalSection(&s->lock);
		BOOL ok = freerdp_check_event_handles(context);
		LeaveCriticalSection(&s->lock);
		if (!ok)
		{
			UINT32 error = freerdp_get_last_error(context);
			if (error != FREERDP_ERROR_SUCCESS)
				snprintf(reason, sizeof(reason), "%s", freerdp_get_last_error_string(error));
			break;
		}
	}

	freerdp_disconnect(context->instance);
	if (s->on_disconnect)
		s->on_disconnect(s->user, reason);
	return 0;
}

/* ---------------------------------------------------------------------------------------------
 * Exported API
 * ------------------------------------------------------------------------------------------- */

/*
 * winpr loads OpenSSL's "legacy" provider for MD4/RC4 (NTLM). OpenSSL looks for it in the folder
 * fixed at its build (Homebrew's Cellar, "C:\Program Files\OpenSSL\bin"), so the packages ship it
 * next to this shim and point OPENSSL_MODULES here. Without a bundled module (a development build
 * against Homebrew) the default stays.
 */
static BOOL CALLBACK sd_init_crypto_modules(PINIT_ONCE once, PVOID param, PVOID* context)
{
	WINPR_UNUSED(once);
	WINPR_UNUSED(param);
	WINPR_UNUSED(context);
#ifdef _WIN32
	HMODULE self = NULL;
	WCHAR dir[MAX_PATH];
	if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
	                        (LPCWSTR)(void*)sd_init_crypto_modules, &self))
		return TRUE;
	DWORD length = GetModuleFileNameW(self, dir, MAX_PATH);
	if (length == 0 || length >= MAX_PATH)
		return TRUE;
	WCHAR* slash = wcsrchr(dir, L'\\');
	if (!slash)
		return TRUE;
	*slash = L'\0';
	WCHAR module[MAX_PATH];
	if (_snwprintf_s(module, MAX_PATH, _TRUNCATE, L"%ls\\legacy.dll", dir) < 0)
		return TRUE;
	if (GetFileAttributesW(module) != INVALID_FILE_ATTRIBUTES)
		_wputenv_s(L"OPENSSL_MODULES", dir);
#else
	Dl_info info;
	char dir[4096];
	char module[4096 + 16];
	if (!dladdr((const void*)sd_init_crypto_modules, &info) || !info.dli_fname)
		return TRUE;
	if (snprintf(dir, sizeof(dir), "%s", info.dli_fname) >= (int)sizeof(dir))
		return TRUE;
	char* slash = strrchr(dir, '/');
	if (!slash)
		return TRUE;
	*slash = '\0';
	snprintf(module, sizeof(module), "%s/legacy.dylib", dir);
	struct stat st;
	if (stat(module, &st) == 0)
		setenv("OPENSSL_MODULES", dir, 1);
#endif
	return TRUE;
}

static void sd_use_bundled_crypto_modules(void)
{
	static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
	InitOnceExecuteOnce(&once, sd_init_crypto_modules, NULL, NULL);
}

/* MD4 and RC4 as NTLM uses them; known-answer vectors (RFC 1320, the classic RC4 "Key" vector). Returns 1 when both work. */
SD_API int sd_selftest(void)
{
	static const BYTE md4_abc[16] = { 0xa4, 0x48, 0x01, 0x7a, 0xaf, 0x21, 0xd8, 0x52,
		                              0x5f, 0xc1, 0x0a, 0xe8, 0x7a, 0xa6, 0x72, 0x9d };
	static const BYTE rc4_expected[9] = { 0xbb, 0xf3, 0x16, 0xe8, 0xd9, 0x40, 0xaf, 0x0a, 0xd3 };
	BYTE digest[16] = { 0 };
	BYTE cipher[9] = { 0 };

	sd_use_bundled_crypto_modules();
	if (!winpr_InitializeSSL(WINPR_SSL_INIT_DEFAULT)) /* as FreeRDP does before connecting; loads the providers */
		return 0;
	if (!winpr_Digest(WINPR_MD_MD4, "abc", 3, digest, sizeof(digest)) || memcmp(digest, md4_abc, sizeof(digest)) != 0)
		return 0;
	WINPR_RC4_CTX* rc4 = winpr_RC4_New("Key", 3);
	if (!rc4)
		return 0;
	BOOL ok = winpr_RC4_Update(rc4, sizeof(cipher), "Plaintext", cipher);
	winpr_RC4_Free(rc4);
	return ok && memcmp(cipher, rc4_expected, sizeof(cipher)) == 0;
}

SD_API void* sd_create(void* user, sd_frame_cb on_frame, sd_resize_cb on_resize,
                       sd_disconnect_cb on_disconnect, sd_clipboard_cb on_clipboard,
                       sd_files_cb on_files, sd_progress_cb on_progress, sd_verify_cb on_verify)
{
	sd_use_bundled_crypto_modules();

	RDP_CLIENT_ENTRY_POINTS entry = { 0 };
	entry.Size = sizeof(RDP_CLIENT_ENTRY_POINTS);
	entry.Version = RDP_CLIENT_INTERFACE_VERSION;
	entry.ContextSize = sizeof(sd_context);
	entry.ClientNew = sd_client_new;
	entry.ClientFree = sd_client_free;
	entry.ClientStart = sd_client_start;
	entry.ClientStop = sd_client_stop;

	rdpContext* context = freerdp_client_context_new(&entry);
	if (!context)
		return NULL;

	sd_context* s = (sd_context*)context;
	s->user = user;
	s->on_frame = on_frame;
	s->on_resize = on_resize;
	s->on_disconnect = on_disconnect;
	s->on_clipboard = on_clipboard;
	s->on_files = on_files;
	s->on_progress = on_progress;
	s->on_verify = on_verify;
	return s;
}

/* Blocks until connected or failed. Returns 0 on success, otherwise writes a reason into error. */
SD_API int sd_connect(void* handle, const char* host, int port, const char* user, const char* domain,
                      const char* password, int width, int height, char* error, int error_len)
{
	sd_context* s = (sd_context*)handle;
	rdpContext* context = &s->common.context;
	rdpSettings* settings = context->settings;

	BOOL ok = freerdp_settings_set_string(settings, FreeRDP_ServerHostname, host) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, (UINT32)port) &&
	          freerdp_settings_set_string(settings, FreeRDP_Username, user) &&
	          freerdp_settings_set_string(settings, FreeRDP_Password, password) &&
	          (!domain || freerdp_settings_set_string(settings, FreeRDP_Domain, domain)) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, (UINT32)width) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, (UINT32)height) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_ColorDepth, 32) &&
	          freerdp_settings_set_bool(settings, FreeRDP_SoftwareGdi, TRUE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_SupportGraphicsPipeline, TRUE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_RedirectClipboard, TRUE) &&
	          freerdp_settings_set_string(settings, FreeRDP_ClientHostname, "ServerDesk") &&
	          /* TLS or NLA only: legacy RDP Standard Security has no certificate, so a downgrade would
	           * skip the trust check and send credentials over RC4. */
	          freerdp_settings_set_bool(settings, FreeRDP_RdpSecurity, FALSE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_TlsSecurity, TRUE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_NlaSecurity, TRUE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_NegotiateSecurityLayer, TRUE);
	if (!ok)
	{
		snprintf(error, (size_t)error_len, "Ayarlar uygulanamadı");
		return -1;
	}

	if (!freerdp_connect(context->instance))
	{
		UINT32 code = freerdp_get_last_error(context);
		snprintf(error, (size_t)error_len, "%s (%s)", freerdp_get_last_error_string(code),
		         freerdp_get_last_error_name(code));
		return -1;
	}

	/* Defense in depth: a session that never presented a certificate was not verified. */
	if (s->fingerprint[0] == '\0')
	{
		freerdp_disconnect(context->instance);
		snprintf(error, (size_t)error_len, "Sunucu sertifikası doğrulanmadı; bağlantı kesildi.");
		return -1;
	}

	/* The password is no longer needed once authenticated. */
	(void)freerdp_settings_set_string(settings, FreeRDP_Password, NULL);

	s->thread = CreateThread(NULL, 0, sd_loop, s, 0, NULL);
	if (!s->thread)
	{
		snprintf(error, (size_t)error_len, "Olay döngüsü başlatılamadı");
		freerdp_disconnect(context->instance);
		return -1;
	}
	return 0;
}

SD_API void sd_get_size(void* handle, int* width, int* height)
{
	sd_context* s = (sd_context*)handle;
	EnterCriticalSection(&s->lock);
	rdpGdi* gdi = s->common.context.gdi;
	*width = gdi ? (int)gdi->width : 0;
	*height = gdi ? (int)gdi->height : 0;
	LeaveCriticalSection(&s->lock);
}

SD_API const char* sd_get_fingerprint(void* handle)
{
	return ((sd_context*)handle)->fingerprint;
}

SD_API void sd_copy_region(void* handle, int x, int y, int w, int h, BYTE* dest, int dest_stride)
{
	sd_context* s = (sd_context*)handle;
	EnterCriticalSection(&s->lock);
	rdpGdi* gdi = s->common.context.gdi;
	if (gdi && gdi->primary_buffer)
	{
		if (x + w > (int)gdi->width)
			w = (int)gdi->width - x;
		if (y + h > (int)gdi->height)
			h = (int)gdi->height - y;
		for (int row = y; row < y + h; row++)
			memcpy(dest + (size_t)row * (size_t)dest_stride + (size_t)x * 4,
			       gdi->primary_buffer + (size_t)row * gdi->stride + (size_t)x * 4, (size_t)w * 4);
	}
	LeaveCriticalSection(&s->lock);
}

SD_API void sd_send_key(void* handle, int scancode, int extended, int down)
{
	sd_context* s = (sd_context*)handle;
	freerdp_input_send_keyboard_event_ex(s->common.context.input, down ? TRUE : FALSE, FALSE,
	                                     MAKE_RDP_SCANCODE((UINT32)scancode, extended ? TRUE : FALSE));
}

SD_API void sd_mouse_move(void* handle, int x, int y)
{
	sd_context* s = (sd_context*)handle;
	freerdp_input_send_mouse_event(s->common.context.input, PTR_FLAGS_MOVE, (UINT16)x, (UINT16)y);
}

/* button: 0 left, 1 right, 2 middle, 3 X1, 4 X2 */
SD_API void sd_mouse_button(void* handle, int button, int down, int x, int y)
{
	sd_context* s = (sd_context*)handle;
	rdpInput* input = s->common.context.input;
	if (button <= 2)
	{
		static const UINT16 flags[] = { PTR_FLAGS_BUTTON1, PTR_FLAGS_BUTTON2, PTR_FLAGS_BUTTON3 };
		freerdp_input_send_mouse_event(input, flags[button] | (down ? PTR_FLAGS_DOWN : 0), (UINT16)x,
		                               (UINT16)y);
	}
	else
	{
		UINT16 xflags = (button == 3 ? PTR_XFLAGS_BUTTON1 : PTR_XFLAGS_BUTTON2) | (down ? PTR_XFLAGS_DOWN : 0);
		freerdp_input_send_extended_mouse_event(input, xflags, (UINT16)x, (UINT16)y);
	}
}

/* delta: wheel units, 120 per notch. Sent in steps that fit the 9-bit signed rotation field. */
SD_API void sd_mouse_wheel(void* handle, int delta, int horizontal, int x, int y)
{
	sd_context* s = (sd_context*)handle;
	rdpInput* input = s->common.context.input;
	while (delta != 0)
	{
		int step = delta > 120 ? 120 : (delta < -120 ? -120 : delta);
		delta -= step;
		UINT16 flags = (horizontal ? PTR_FLAGS_HWHEEL : PTR_FLAGS_WHEEL) | ((UINT16)step & WheelRotationMask);
		freerdp_input_send_mouse_event(input, flags, (UINT16)x, (UINT16)y);
	}
}

static void sd_set_offer(sd_context* s, sd_offer offer, const char* text, const char* uri_list)
{
	EnterCriticalSection(&s->clip_lock);
	free(s->local_text);
	free(s->local_uri_list);
	s->local_text = text ? _strdup(text) : NULL;
	s->local_uri_list = uri_list ? _strdup(uri_list) : NULL;
	s->offer = offer;
	LeaveCriticalSection(&s->clip_lock);

	if (s->clip && s->clip_ready)
		(void)sd_clip_send_format_list(s);
}

/* Offers local text to the server. NULL or empty clears the offer. */
SD_API void sd_set_clipboard_text(void* handle, const char* utf8)
{
	const BOOL has = utf8 && *utf8;
	sd_set_offer((sd_context*)handle, has ? SD_OFFER_TEXT : SD_OFFER_NONE, has ? utf8 : NULL, NULL);
}

/* Offers local files to the server as an RFC 2483 URI list (file:// URIs, CRLF-separated). */
SD_API void sd_set_clipboard_files(void* handle, const char* uri_list)
{
	const BOOL has = uri_list && *uri_list;
	sd_set_offer((sd_context*)handle, has ? SD_OFFER_FILES : SD_OFFER_NONE, NULL, has ? uri_list : NULL);
}

/* Folder that receives files copied on the server; each copy gets its own clip-N subfolder. */
SD_API void sd_set_download_dir(void* handle, const char* dir)
{
	sd_context* s = (sd_context*)handle;
	snprintf(s->download_dir, sizeof(s->download_dir), "%s", dir ? dir : "");
}

/* Returns 1 when the session has ended; 0 when its thread is still busy, and then the handle must not be freed. */
SD_API int sd_disconnect(void* handle)
{
	sd_context* s = (sd_context*)handle;
	SetEvent(s->stop_event);
	if (s->thread)
	{
		if (WaitForSingleObject(s->thread, 15000) != WAIT_OBJECT_0)
			return 0;
		CloseHandle(s->thread);
		s->thread = NULL;
	}
	return 1;
}

SD_API void sd_free(void* handle)
{
	if (handle)
		freerdp_client_context_free(&((sd_context*)handle)->common.context);
}
