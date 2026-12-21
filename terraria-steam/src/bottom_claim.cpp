#include "bottom_claim.h"
#include <X11/Xlib.h>
#include <X11/Xatom.h>

// Armada bottom Gamescope's companion application ID, also used by Peanuts
// Native Linux for the same display. XChangeProperty format 32 uses unsigned
// long elements on LP64, despite the on-wire property being 32-bit.
bool claimBottomWindow(WId window) {
    if (!window) return false;
    Display *display = XOpenDisplay(nullptr);
    if (!display) return false;
    const Window xid = static_cast<Window>(window);
    constexpr unsigned long appid = 852199;
    const Atom steam = XInternAtom(display, "STEAM_GAME", False);
    const Atom base = XInternAtom(display, "GAMESCOPECTRL_BASELAYER_APPID", False);
    XChangeProperty(display, xid, steam, XA_CARDINAL, 32, PropModeReplace,
                    reinterpret_cast<const unsigned char*>(&appid), 1);
    XChangeProperty(display, xid, base, XA_CARDINAL, 32, PropModeReplace,
                    reinterpret_cast<const unsigned char*>(&appid), 1);
    XRaiseWindow(display, xid);
    XSync(display, False);
    XCloseDisplay(display);
    return true;
}
