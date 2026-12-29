module;

#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <functional>
#ifdef _DEBUG
#include <fstream>
#include <mutex>
#include <string>
#endif

export module window.Window;

import plugin.Config;
import taskbar.Taskbar;
import taskbar.Registry;
import window.Renderer;

#ifdef _DEBUG
static std::mutex g_logMutex;

static auto getWindowLogStream() -> std::ofstream & {
    static std::ofstream ofs(L"./dll.log", std::ios::app);
    return ofs;
}

static void logWindow(const std::string &msg) {
    std::lock_guard<std::mutex> lock(g_logMutex);
    auto &ofs = getWindowLogStream();
    if (ofs.is_open()) {
        ofs << "[Window] " << msg << '\n';
        ofs.flush();
    }
}

#define LOG_WINDOW(msg) logWindow(msg)
#else
#define LOG_WINDOW(msg) ((void)0)
#endif

// 输入为屏幕坐标，输出为任务栏客户区坐标。未找到边界时不能把无效宽度传给 DXGI。
static constexpr auto lyricArea(RECT frame, RECT tasks, RECT tray, RECT widgets,
                                TASKBAR_WINDOW_ALIGNMENT alignment, int marginLeft, int marginRight,
                                int horizontalOffset) -> RECT {
    if (frame.right <= frame.left || frame.bottom <= frame.top) return {};

    auto left = frame.left;
    auto right = frame.right;
    if (alignment != TASKBAR_WINDOW_ALIGNMENT_CENTER) {
        if (tasks.left < frame.left || tasks.right > frame.right || tasks.left >= tasks.right) return {};
        if (alignment == TASKBAR_WINDOW_ALIGNMENT_RIGHT) {
            if (tray.left >= tray.right || tray.left > frame.right) return {};
            left = tasks.right;
            right = tray.left;
        } else {
            if (widgets.right > widgets.left) left = std::max(left, widgets.right);
            right = tasks.left;
        }
    }

    if (right <= left) return {};
    const auto width = right - left - marginLeft - marginRight;
    const auto frameWidth = frame.right - frame.left;
    if (width <= 0 || width > frameWidth) return {};
    const auto x = std::clamp(left - frame.left + marginLeft + horizontalOffset, 0L, frameWidth - width);
    return {x, 0, x + width, frame.bottom - frame.top};
}

static_assert([] {
    constexpr RECT frame{0, 1152, 1920, 1200};
    constexpr RECT tasks{694, 1152, 1227, 1200};
    constexpr RECT tray{1599, 1152, 1920, 1200};
    constexpr auto right = lyricArea(frame, tasks, tray, {}, TASKBAR_WINDOW_ALIGNMENT_RIGHT, 0, 0, 0);
    constexpr auto left = lyricArea(frame, tasks, {}, {}, TASKBAR_WINDOW_ALIGNMENT_LEFT, 0, 0, 0);
    return right.left == 1227 && right.right == 1599 && right.bottom == 48 &&
           left.left == 0 && left.right == 694 &&
           lyricArea(frame, tasks, {}, {}, TASKBAR_WINDOW_ALIGNMENT_RIGHT, 0, 0, 0).right == 0 &&
           lyricArea(frame, tasks, tray, {}, TASKBAR_WINDOW_ALIGNMENT_RIGHT, 0, 400, 0).right == 0;
}());

export class Window {
private:
    std::atomic<HWND> hwnd{nullptr};
    bool delayedRefreshScheduled = false;
    bool playbackTimerRunning = false;
    std::chrono::steady_clock::time_point lastPaintTime{};
    bool hasLastPaintTime = false;
    static constexpr UINT WM_APP_REFRESH = WM_APP + 1;
    static constexpr UINT WM_APP_UPDATE_LAYOUT = WM_APP + 2;
    static constexpr UINT WM_APP_SCHEDULE_REFRESH = WM_APP + 3;
    static constexpr UINT_PTR DELAYED_REFRESH_TIMER_ID = 3;
    static constexpr UINT_PTR PLAYBACK_ANIMATION_TIMER_ID = 4;
    static constexpr UINT PLAYBACK_ANIMATION_INTERVAL_MS = 33;
    static constexpr long long MIN_TIMER_REPAINT_GAP_MS = 20;

    auto syncPlaybackTimer(const HWND currentHwnd, const Config &state) -> void {
        if (!currentHwnd) return;
        const auto shouldRun = shouldAnimatePlayback(state);
        if (shouldRun && !this->playbackTimerRunning) {
            if (SetTimer(currentHwnd, PLAYBACK_ANIMATION_TIMER_ID, PLAYBACK_ANIMATION_INTERVAL_MS, nullptr) != 0) {
                this->playbackTimerRunning = true;
            }
        } else if (!shouldRun && this->playbackTimerRunning) {
            KillTimer(currentHwnd, PLAYBACK_ANIMATION_TIMER_ID);
            this->playbackTimerRunning = false;
        }
    }

    static auto CALLBACK WindowProc(const HWND hwnd, const UINT message, const WPARAM wParam, const LPARAM lParam) -> LRESULT {
        if (message == WM_CREATE) [[unlikely]] {
            const auto create = reinterpret_cast<LPCREATESTRUCT>(lParam);
            const auto window = static_cast<Window *>(create->lpCreateParams);
            SetWindowLongPtr(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(window));
        }
        if (const auto that = reinterpret_cast<Window *>(GetWindowLongPtr(hwnd, GWLP_USERDATA))) [[likely]] {
            if (message == WM_APP_REFRESH) {
                if (that->delayedRefreshScheduled) {
                    KillTimer(hwnd, DELAYED_REFRESH_TIMER_ID);
                    that->delayedRefreshScheduled = false;
                }
                LOG_WINDOW("WindowProc - received WM_APP_REFRESH message");
                that->refresh();
                return 0;
            }
            if (message == WM_APP_UPDATE_LAYOUT) {
                that->update();
                return 0;
            }
            if (message == WM_APP_SCHEDULE_REFRESH) {
                if (!that->delayedRefreshScheduled) {
                    that->delayedRefreshScheduled = true;
                    const auto delayMs = wParam > 0 ? static_cast<UINT>(wParam) : 50U;
                    SetTimer(hwnd, DELAYED_REFRESH_TIMER_ID, delayMs, nullptr);
                }
                return 0;
            }
            return that->handleMessage(hwnd, message, wParam, lParam);
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    auto handleMessage(const HWND hwnd, const UINT message, const WPARAM wParam, const LPARAM lParam) -> LRESULT {
        switch (message) {
            case WM_CREATE: {
                this->hwnd.store(hwnd, std::memory_order_release);
                this->taskbar.initialize();
                this->taskbar.setListener([this] { this->postUpdateLayout(); });
                this->renderer.onCreate(hwnd);
                // 主动调用一次 update() 来初始化窗口尺寸和位置
                LOG_WINDOW("WM_CREATE - calling update() to initialize window size");
                this->update();
                break;
            }
            case WM_SIZE: {
                const auto width = LOWORD(lParam);
                const auto height = HIWORD(lParam);
                const auto dpi = GetDpiForWindow(hwnd);
                LOG_WINDOW("WM_SIZE - width: " + std::to_string(width) + 
                         ", height: " + std::to_string(height) + 
                         ", dpi: " + std::to_string(dpi));
                this->renderer.onSize(width, height, dpi);
                break;
            }
            case WM_PAINT: {
                this->renderer.onPaint();
                ValidateRect(hwnd, nullptr);
                break;
            }
            case WM_TIMER: {
                if (wParam == DELAYED_REFRESH_TIMER_ID) {
                    KillTimer(hwnd, DELAYED_REFRESH_TIMER_ID);
                    this->delayedRefreshScheduled = false;
                    this->refresh();
                } else if (wParam == PLAYBACK_ANIMATION_TIMER_ID) {
                    const auto now = std::chrono::steady_clock::now();
                    const auto state = snapshotConfig();
                    const auto keepRunning = shouldAnimatePlayback(state, now);
                    const auto recentlyPainted = this->hasLastPaintTime &&
                        std::chrono::duration_cast<std::chrono::milliseconds>(now - this->lastPaintTime).count() < MIN_TIMER_REPAINT_GAP_MS;
                    if (!recentlyPainted || !keepRunning) {
                        // Draw one final clamped frame when playback completes or pauses.
                        this->renderer.onPaint();
                        this->lastPaintTime = now;
                        this->hasLastPaintTime = true;
                    }
                    if (!keepRunning && this->playbackTimerRunning) {
                        KillTimer(hwnd, PLAYBACK_ANIMATION_TIMER_ID);
                        this->playbackTimerRunning = false;
                    }
                }
                break;
            }
            case WM_CLOSE: {
                DestroyWindow(hwnd);
                break;
            }
            case WM_DESTROY: {
                if (this->delayedRefreshScheduled) {
                    KillTimer(hwnd, DELAYED_REFRESH_TIMER_ID);
                    this->delayedRefreshScheduled = false;
                }
                if (this->playbackTimerRunning) {
                    KillTimer(hwnd, PLAYBACK_ANIMATION_TIMER_ID);
                    this->playbackTimerRunning = false;
                }
                this->taskbar.shutdown();
                this->hwnd.store(nullptr, std::memory_order_release);
                PostQuitMessage(0);
                break;
            }
            case WM_NCHITTEST:
                return HTTRANSPARENT;
            default: return DefWindowProc(hwnd, message, wParam, lParam);
        }
        return 0;
    }

public:
    Renderer renderer{};
    Taskbar taskbar{};

    ~Window() {
        this->taskbar.shutdown();
        if (const auto currentHwnd = this->hwnd.exchange(nullptr, std::memory_order_acq_rel)) {
            DestroyWindow(currentHwnd);
        }
    }


    auto create() -> void {
        // UI Automation 返回物理屏幕坐标，保持任务栏子窗口使用相同的 DPI 单位。
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        const auto dll_instance = GetModuleHandleW(nullptr);
        const auto class_name = L"taskbar_lyrics_kamusic";
        WNDCLASSEXW wc{
            .cbSize = sizeof(WNDCLASSEXW),
            .lpfnWndProc = Window::WindowProc,
            .hInstance = dll_instance,
            .lpszClassName = class_name,
        };
        RegisterClassExW(&wc);
        CreateWindowExW(
            WS_EX_NOPARENTNOTIFY | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP,
            class_name,
            nullptr,
            WS_CHILD | WS_VISIBLE,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            Taskbar::getHWND(),
            nullptr,
            dll_instance,
            this
        );
    }

    auto runner() -> void {
        MSG msg{};
        while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    auto refresh() -> void {
        if (const auto currentHwnd = this->hwnd.load(std::memory_order_acquire)) {
            LOG_WINDOW("refresh() called - directly calling onPaint");
            // 直接调用绘制，不依赖 Windows 消息机制
            this->renderer.onPaint();
            this->lastPaintTime = std::chrono::steady_clock::now();
            this->hasLastPaintTime = true;
            this->syncPlaybackTimer(currentHwnd, snapshotConfig());
            LOG_WINDOW("refresh() completed");
        } else {
            LOG_WINDOW("refresh() called but hwnd is null!");
        }
    }

    // 窗口是否已就绪（是否有 HWND）
    auto isReady() const -> bool {
        return this->hwnd.load(std::memory_order_acquire) != nullptr;
    }

    // 以异步消息请求刷新（线程安全）
    auto postRefresh() -> void {
        if (const auto currentHwnd = this->hwnd.load(std::memory_order_acquire)) {
            LOG_WINDOW("postRefresh() - posting WM_APP_REFRESH message");
            PostMessageW(currentHwnd, WM_APP_REFRESH, 0, 0);
        } else {
            LOG_WINDOW("postRefresh() - hwnd is null!");
        }
    }

    auto postScheduleRefresh(UINT delayMs) -> void {
        if (const auto currentHwnd = this->hwnd.load(std::memory_order_acquire)) {
            PostMessageW(currentHwnd, WM_APP_SCHEDULE_REFRESH, static_cast<WPARAM>(delayMs), 0);
        }
    }

    auto postUpdateLayout() -> void {
        if (const auto currentHwnd = this->hwnd.load(std::memory_order_acquire)) {
            PostMessageW(currentHwnd, WM_APP_UPDATE_LAYOUT, 0, 0);
        }
    }

    auto postClose() -> void {
        if (const auto currentHwnd = this->hwnd.load(std::memory_order_acquire)) {
            PostMessageW(currentHwnd, WM_CLOSE, 0, 0);
        }
    }

    auto update() -> void {
        const auto currentHwnd = this->hwnd.load(std::memory_order_acquire);
        if (currentHwnd == nullptr) [[unlikely]] {
            LOG_WINDOW("update() called but hwnd is null!");
            return;
        }

        const auto state = snapshotConfig();

        const auto parent = GetParent(currentHwnd);
        RECT frame{};
        if (!parent || !GetClientRect(parent, &frame)) return;
        MapWindowPoints(parent, HWND_DESKTOP, reinterpret_cast<POINT *>(&frame), 2);

        auto alignment = state.window_alignment;
        if (alignment == TASKBAR_WINDOW_ALIGNMENT_AUTO) {
            alignment = Registry::isTaskbarCentered() ? TASKBAR_WINDOW_ALIGNMENT_LEFT : TASKBAR_WINDOW_ALIGNMENT_RIGHT;
        }
        const auto tasks = this->taskbar.getRectForTaskList();
        const auto tray = alignment == TASKBAR_WINDOW_ALIGNMENT_RIGHT ? this->taskbar.getRectForTrayFrame() : RECT{};
        const auto widgets = alignment == TASKBAR_WINDOW_ALIGNMENT_LEFT ? this->taskbar.getRectForWidgetsButton() : RECT{};
        const auto area = lyricArea(frame, tasks, tray, widgets, alignment,
                                    state.margin_left, state.margin_right, state.horizontal_offset);
        if (IsRectEmpty(&area)) {
            // 空间不足时收起旧窗口，等待任务栏布局变化后重算。
            MoveWindow(currentHwnd, 0, 0, 0, 0, false);
            return;
        }

        BringWindowToTop(currentHwnd);
        MoveWindow(currentHwnd, area.left, area.top, area.right - area.left, area.bottom - area.top, false);
        RedrawWindow(currentHwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);

        LOG_WINDOW("update() - MoveWindow completed");
    }
};
