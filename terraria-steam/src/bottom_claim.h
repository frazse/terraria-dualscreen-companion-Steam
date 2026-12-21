#pragma once
#include <QtGui/qwindowdefs.h>

// Claims only this panel's own X11 window. Nothing on the primary display is modified.
bool claimBottomWindow(WId window);
