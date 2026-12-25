module;

#include <Windows.h>
#include <functional>

export module taskbar.Registry;

export class Registry {
public:
    static auto isTaskbarCentered() -> bool {
        HKEY hKey = nullptr;
        bool result = false;
        if (RegOpenKeyExW(
                HKEY_CURRENT_USER,
                LR"(Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced)",
                0,
                KEY_READ,
                &hKey) == ERROR_SUCCESS) {
            DWORD value = 0;
            DWORD size = sizeof(value);
            if (RegQueryValueExW(hKey, L"TaskbarAl", nullptr, nullptr, reinterpret_cast<LPBYTE>(&value), &size) == ERROR_SUCCESS) {
                result = (value == 1);
            }
            RegCloseKey(hKey);
        }
        return result;
    }

    static auto isWidgetsEnabled() -> bool {
        HKEY hKey = nullptr;
        bool result = false;
        if (RegOpenKeyExW(
                HKEY_CURRENT_USER,
                LR"(Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced)",
                0,
                KEY_READ,
                &hKey) == ERROR_SUCCESS) {
            DWORD value = 1;
            DWORD size = sizeof(value);
            RegQueryValueExW(hKey, L"TaskbarDa", nullptr, nullptr, reinterpret_cast<LPBYTE>(&value), &size);
            result = (value != 0);
            RegCloseKey(hKey);
        }
        return result;
    }

    static auto watchLoop(const std::function<void()> &callback, HANDLE stopEvent) -> void {
        HKEY hKey = nullptr;
        if (RegOpenKeyExW(
                HKEY_CURRENT_USER,
                LR"(Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced)",
                0,
                KEY_NOTIFY,
                &hKey) != ERROR_SUCCESS) {
            return;
        }

        HANDLE changeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!changeEvent) {
            RegCloseKey(hKey);
            return;
        }

        while (true) {
            if (RegNotifyChangeKeyValue(hKey, FALSE, REG_NOTIFY_CHANGE_LAST_SET, changeEvent, TRUE) != ERROR_SUCCESS) {
                break;
            }

            if (stopEvent) {
                HANDLE handles[2] = {stopEvent, changeEvent};
                const DWORD waitResult = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
                if (waitResult == WAIT_OBJECT_0 + 1) {
                    callback();
                } else {
                    break;
                }
            } else {
                const DWORD waitResult = WaitForSingleObject(changeEvent, INFINITE);
                if (waitResult == WAIT_OBJECT_0) {
                    callback();
                } else {
                    break;
                }
            }
        }

        CloseHandle(changeEvent);
        RegCloseKey(hKey);
    }
};
