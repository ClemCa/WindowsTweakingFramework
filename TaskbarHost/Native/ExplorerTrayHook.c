#define WIN32_LEAN_AND_MEAN
#include <windows.h>

static const WCHAR holdProperty[] = L"WindowsTweakingFramework.KeepTrayVisible";

__declspec(dllexport) LRESULT CALLBACK KeepTaskbarVisible(int code, WPARAM remove, LPARAM data)
{
    if (code == HC_ACTION && remove == PM_REMOVE) {
        MSG *message = (MSG *)data;
        // On the verified taskbar builds, timer 2 is the tray's auto-hide check.
        if (message->hwnd && message->message == WM_TIMER &&
            message->wParam == 2 && message->lParam == 0) {
            HWND keeper = (HWND)GetPropW(message->hwnd, holdProperty);
            // The reciprocal property disappears if the supervisor exits.
            if (keeper && GetPropW(keeper, holdProperty) == message->hwnd) {
                WCHAR name[32];
                if (GetClassNameW(message->hwnd, name, ARRAYSIZE(name)) &&
                    (lstrcmpW(name, L"Shell_TrayWnd") == 0 || lstrcmpW(name, L"Shell_SecondaryTrayWnd") == 0))
                    message->message = WM_NULL;
            }
        }
    }
    return CallNextHookEx(NULL, code, remove, data);
}
