#include <Carbon/Carbon.h>
#include <stdint.h>

typedef void (*tokensnip_hotkey_callback_t)(void);

static EventHotKeyRef g_hotKeyRef = NULL;
static EventHandlerRef g_handlerRef = NULL;
static tokensnip_hotkey_callback_t g_callback = NULL;

static const OSType kTokenSnipSignature = 'TSNP';
static const UInt32 kTokenSnipHotKeyId = 1;

static OSStatus tokenSnipHotKeyHandler(EventHandlerCallRef nextHandler, EventRef event, void *userData) {
    (void)nextHandler;
    (void)userData;

    EventHotKeyID hotKeyId;
    OSStatus status = GetEventParameter(
        event,
        kEventParamDirectObject,
        typeEventHotKeyID,
        NULL,
        sizeof(hotKeyId),
        NULL,
        &hotKeyId);

    if (status == noErr && hotKeyId.signature == kTokenSnipSignature && hotKeyId.id == kTokenSnipHotKeyId) {
        tokensnip_hotkey_callback_t cb = g_callback;
        if (cb != NULL) {
            cb();
        }
        return noErr;
    }

    return eventNotHandledErr;
}

int32_t tokensnip_register_option_shift_s(tokensnip_hotkey_callback_t callback) {
    if (callback == NULL) {
        return -1;
    }

    if (g_hotKeyRef != NULL) {
        UnregisterEventHotKey(g_hotKeyRef);
        g_hotKeyRef = NULL;
    }

    g_callback = callback;

    if (g_handlerRef == NULL) {
        EventTypeSpec eventType;
        eventType.eventClass = kEventClassKeyboard;
        eventType.eventKind = kEventHotKeyPressed;

        OSStatus installStatus = InstallEventHandler(
            GetApplicationEventTarget(),
            NewEventHandlerUPP(tokenSnipHotKeyHandler),
            1,
            &eventType,
            NULL,
            &g_handlerRef);

        if (installStatus != noErr) {
            g_callback = NULL;
            return (int32_t)installStatus;
        }
    }

    EventHotKeyID hotKeyId;
    hotKeyId.signature = kTokenSnipSignature;
    hotKeyId.id = kTokenSnipHotKeyId;

    // Option + Shift + S (kVK_ANSI_S = 1, optionKey | shiftKey).
    OSStatus regStatus = RegisterEventHotKey(
        kVK_ANSI_S,
        optionKey | shiftKey,
        hotKeyId,
        GetApplicationEventTarget(),
        0,
        &g_hotKeyRef);

    if (regStatus != noErr) {
        g_hotKeyRef = NULL;
        return (int32_t)regStatus;
    }

    return 0;
}

void tokensnip_unregister_hotkey(void) {
    if (g_hotKeyRef != NULL) {
        UnregisterEventHotKey(g_hotKeyRef);
        g_hotKeyRef = NULL;
    }

    if (g_handlerRef != NULL) {
        RemoveEventHandler(g_handlerRef);
        g_handlerRef = NULL;
    }

    g_callback = NULL;
}
