module;

#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <memory>
#include <mutex>
#include <thread>

export module plugin.Plugin;

import plugin.Config;
import window.Window;
import window.WindowWin10;
import utils.WindowsVersion;

export class Plugin {
public:
    HANDLE mutex = nullptr;
    Window *window = nullptr;
    WindowWin10 *windowWin10 = nullptr;
    bool isWin10Mode = false;

private:
    std::mutex windowMutex;
    std::thread windowThread;
    DWORD windowThreadId = 0;
    std::atomic<bool> ready{false};
    std::atomic<bool> stopping{false};
    std::atomic<bool> refreshPending{false};
    std::atomic<bool> layoutPending{false};
    std::mutex refreshMutex;
    std::chrono::steady_clock::time_point lastRefreshTime;
    static constexpr int MIN_REFRESH_INTERVAL_MS = 50; // 最小刷新间隔：50ms (20fps)

    Plugin() : lastRefreshTime(std::chrono::steady_clock::now() - std::chrono::milliseconds(MIN_REFRESH_INTERVAL_MS)) {
        this->mutex = CreateMutexW(nullptr, TRUE, L"Local\\KaMusic-Taskbar-Lyrics");
        if (!this->mutex || GetLastError() == ERROR_ALREADY_EXISTS) {
            if (this->mutex) {
                CloseHandle(this->mutex);
                this->mutex = nullptr;
            }
        } else {
            this->initialize();
        }
    }

    ~Plugin() {
        this->shutdownInstance();
    }

    auto initialize() -> void {
        WindowsVersion::initialize();
        this->isWin10Mode = WindowsVersion::isWindows10();

        this->windowThread = std::thread([this] {
            {
                std::lock_guard lock(this->windowMutex);
                this->windowThreadId = GetCurrentThreadId();
                if (this->stopping.load(std::memory_order_acquire)) {
                    return;
                }
            }

            if (this->isWin10Mode) {
                auto ownedWindow = std::make_unique<WindowWin10>();
                ownedWindow->create();
                if (!ownedWindow->isReady()) {
                    return;
                }

                bool shouldRun = true;
                {
                    std::lock_guard lock(this->windowMutex);
                    if (this->stopping.load(std::memory_order_acquire)) {
                        shouldRun = false;
                    } else {
                        this->windowWin10 = ownedWindow.get();
                        this->ready.store(true, std::memory_order_release);
                    }
                }

                if (shouldRun) {
                    if (this->layoutPending.exchange(false, std::memory_order_acq_rel)) {
                        ownedWindow->postUpdateLayout();
                    }
                    if (this->refreshPending.exchange(false, std::memory_order_acq_rel)) {
                        ownedWindow->postRefresh();
                    }
                    ownedWindow->runner();
                }

                {
                    std::lock_guard lock(this->windowMutex);
                    this->ready.store(false, std::memory_order_release);
                    this->windowWin10 = nullptr;
                }
            } else {
                auto ownedWindow = std::make_unique<Window>();
                ownedWindow->create();
                if (!ownedWindow->isReady()) {
                    return;
                }

                bool shouldRun = true;
                {
                    std::lock_guard lock(this->windowMutex);
                    if (this->stopping.load(std::memory_order_acquire)) {
                        shouldRun = false;
                    } else {
                        this->window = ownedWindow.get();
                        this->ready.store(true, std::memory_order_release);
                    }
                }

                if (shouldRun) {
                    if (this->layoutPending.exchange(false, std::memory_order_acq_rel)) {
                        ownedWindow->postUpdateLayout();
                    }
                    if (this->refreshPending.exchange(false, std::memory_order_acq_rel)) {
                        ownedWindow->postRefresh();
                    }
                    ownedWindow->runner();
                }

                {
                    std::lock_guard lock(this->windowMutex);
                    this->ready.store(false, std::memory_order_release);
                    this->window = nullptr;
                }
            }
        });
    }

    auto shutdownInstance() -> void {
        this->stopping.store(true, std::memory_order_release);
        this->ready.store(false, std::memory_order_release);

        {
            std::lock_guard lock(this->windowMutex);
            if (this->isWin10Mode && this->windowWin10 && this->windowWin10->isReady()) {
                this->windowWin10->postClose();
            } else if (!this->isWin10Mode && this->window && this->window->isReady()) {
                this->window->postClose();
            } else if (this->windowThreadId != 0) {
                PostThreadMessageW(this->windowThreadId, WM_QUIT, 0, 0);
            }
        }

        if (this->windowThread.joinable()) {
            this->windowThread.join();
        }

        if (this->mutex) {
            ReleaseMutex(this->mutex);
            CloseHandle(this->mutex);
            this->mutex = nullptr;
        }
    }

public:
    static auto getInstance() -> Plugin & {
        static Plugin instance;
        return instance;
    }

    auto hasSingleInstanceLock() const -> bool {
        return this->mutex != nullptr;
    }

    static auto shutdown() -> void {
        Plugin::getInstance().shutdownInstance();
    }

    // 线程安全的刷新请求接口：若 window 就绪则发消息刷新，否则标记为待刷新；
    // 节流期间通过窗口线程定时投递延迟刷新，确保尾帧歌词不会丢失。
    static auto refresh() -> void {
        auto &inst = Plugin::getInstance();
        if (!inst.hasSingleInstanceLock() || inst.stopping.load(std::memory_order_acquire)) {
            return;
        }

        if (!inst.ready.load(std::memory_order_acquire)) {
            inst.refreshPending.store(true, std::memory_order_release);
            return;
        }

        std::lock_guard refreshLock(inst.refreshMutex);
        auto now = std::chrono::steady_clock::now();
        auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(now - inst.lastRefreshTime).count();

        std::lock_guard windowLock(inst.windowMutex);
        if (!inst.ready.load(std::memory_order_acquire)) {
            inst.refreshPending.store(true, std::memory_order_release);
            return;
        }

        if (elapsed >= MIN_REFRESH_INTERVAL_MS) {
            inst.refreshPending.store(false, std::memory_order_release);
            if (inst.isWin10Mode && inst.windowWin10 && inst.windowWin10->isReady()) {
                inst.windowWin10->postRefresh();
            } else if (!inst.isWin10Mode && inst.window && inst.window->isReady()) {
                inst.window->postRefresh();
            }
            inst.lastRefreshTime = now;
        } else {
            inst.refreshPending.store(true, std::memory_order_release);
            const auto delayMs = static_cast<UINT>(
                std::clamp<long long>(MIN_REFRESH_INTERVAL_MS - elapsed, 1, MIN_REFRESH_INTERVAL_MS));
            if (inst.isWin10Mode && inst.windowWin10 && inst.windowWin10->isReady()) {
                inst.windowWin10->postScheduleRefresh(delayMs);
            } else if (!inst.isWin10Mode && inst.window && inst.window->isReady()) {
                inst.window->postScheduleRefresh(delayMs);
            }
        }
    }

    static auto updateLayout() -> void {
        auto &inst = Plugin::getInstance();
        if (!inst.hasSingleInstanceLock() || inst.stopping.load(std::memory_order_acquire)) {
            return;
        }

        std::lock_guard windowLock(inst.windowMutex);
        if (!inst.ready.load(std::memory_order_acquire)) {
            inst.layoutPending.store(true, std::memory_order_release);
            return;
        }

        if (inst.isWin10Mode) {
            if (inst.windowWin10 && inst.windowWin10->isReady()) {
                inst.windowWin10->postUpdateLayout();
            }
        } else if (inst.window && inst.window->isReady()) {
            inst.window->postUpdateLayout();
        }
    }
};
