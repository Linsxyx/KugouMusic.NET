module;

#include <Windows.h>
#include <algorithm>
#include <atomic>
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

export class Window {
private:
    std::atomic<HWND> hwnd{nullptr};
    bool delayedRefreshScheduled = false;
    static constexpr UINT WM_APP_REFRESH = WM_APP + 1;
    static constexpr UINT WM_APP_UPDATE_LAYOUT = WM_APP + 2;
    static constexpr UINT WM_APP_SCHEDULE_REFRESH = WM_APP + 3;
    static constexpr UINT_PTR DELAYED_REFRESH_TIMER_ID = 3;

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
        if (this->hwnd.load(std::memory_order_acquire)) {
            LOG_WINDOW("refresh() called - directly calling onPaint");
            // 直接调用绘制，不依赖 Windows 消息机制
            this->renderer.onPaint();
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

        LOG_WINDOW("update() - calculating window size and position");

        // 添加异常处理，防止在 Windows 10 上因 UI Automation 查询失败而崩溃
        RECT taskbarFrame{}, trayFrameRect{}, widgetsButtonRect{}, taskListRect{};

        try {
            taskbarFrame = this->taskbar.getRectForTaskbarFrame();
            LOG_WINDOW("update() - taskbarFrame: left=" + std::to_string(taskbarFrame.left) +
                     ", right=" + std::to_string(taskbarFrame.right) +
                     ", top=" + std::to_string(taskbarFrame.top) +
                     ", bottom=" + std::to_string(taskbarFrame.bottom));

            trayFrameRect = this->taskbar.getRectForTrayFrame();
            LOG_WINDOW("update() - trayFrameRect retrieved");

            widgetsButtonRect = this->taskbar.getRectForWidgetsButton();
            LOG_WINDOW("update() - widgetsButtonRect retrieved");

            taskListRect = this->taskbar.getRectForTaskList();
            LOG_WINDOW("update() - taskListRect retrieved");
        } catch (...) {
            LOG_WINDOW("update() - Exception caught while getting taskbar rects, using fallback");
            // 如果查询失败，使用任务栏窗口的客户区作为后备
            HWND taskbarHwnd = Taskbar::getHWND();
            if (taskbarHwnd && !GetClientRect(taskbarHwnd, &taskbarFrame)) {
                LOG_WINDOW("update() - GetClientRect failed, using default rect");
                // 使用默认值：假设任务栏在底部，高度40像素
                RECT desktop;
                SystemParametersInfo(SPI_GETWORKAREA, 0, &desktop, 0);
                taskbarFrame = {0, desktop.bottom, desktop.right, desktop.bottom + 40};
            }
            // 其他矩形使用空值
            trayFrameRect = taskListRect = widgetsButtonRect = {0, 0, 0, 0};
        }

        // 验证 taskbarFrame 是否有效
        if (taskbarFrame.right <= taskbarFrame.left || taskbarFrame.bottom <= taskbarFrame.top) {
            LOG_WINDOW("update() - Invalid taskbarFrame, aborting update");
            return;
        }

        auto offset = 0L;
        auto width = 0L;
        auto height = 0L;

        LOG_WINDOW("update() - taskListRect: left=" + std::to_string(taskListRect.left) +
                 ", right=" + std::to_string(taskListRect.right));
        LOG_WINDOW("update() - trayFrameRect: left=" + std::to_string(trayFrameRect.left) +
                 ", right=" + std::to_string(trayFrameRect.right));
        LOG_WINDOW("update() - widgetsButtonRect: left=" + std::to_string(widgetsButtonRect.left) +
                 ", right=" + std::to_string(widgetsButtonRect.right));

        switch (state.window_alignment) {
            case TASKBAR_WINDOW_ALIGNMENT::TASKBAR_WINDOW_ALIGNMENT_AUTO: {
                // 自动模式：根据任务栏图标位置自动调整歌词显示位置
                if (Registry::isTaskbarCentered()) {
                    // 图标居中时：歌词显示在左侧（Widgets按钮右侧到任务列表左侧）
                    LOG_WINDOW("AUTO mode - Taskbar icons centered, displaying lyrics on LEFT");
                    width += taskListRect.left;
                    if (Registry::isWidgetsEnabled()) {
                        offset += widgetsButtonRect.right;
                    }
                } else {
                    // 图标居左时：歌词显示在右侧（任务列表右侧到托盘左侧）
                    LOG_WINDOW("AUTO mode - Taskbar icons left-aligned, displaying lyrics on RIGHT");
                    offset += taskListRect.right;
                    width += trayFrameRect.left;
                }
                LOG_WINDOW("update() - after AUTO: offset=" + std::to_string(offset) + 
                         ", width=" + std::to_string(width));
                break;
            }
            case TASKBAR_WINDOW_ALIGNMENT::TASKBAR_WINDOW_ALIGNMENT_RIGHT: {
                // 强制右对齐：歌词显示在任务列表右侧到托盘左侧
                LOG_WINDOW("RIGHT mode - forcing lyrics on RIGHT");
                offset += taskListRect.right;
                width += trayFrameRect.left;
                LOG_WINDOW("update() - after RIGHT: offset=" + std::to_string(offset) + 
                         ", width=" + std::to_string(width));
                break;
            }
            case TASKBAR_WINDOW_ALIGNMENT::TASKBAR_WINDOW_ALIGNMENT_LEFT: {
                // 强制左对齐：歌词显示在任务栏左侧（Widgets按钮右侧到任务列表左侧）
                if (Registry::isWidgetsEnabled()) {
                    offset += widgetsButtonRect.right;
                    width += taskListRect.left;
                } else {
                    offset += taskbarFrame.left;
                    width += taskListRect.left;
                }
                break;
            }
            case TASKBAR_WINDOW_ALIGNMENT::TASKBAR_WINDOW_ALIGNMENT_CENTER: {
                // 居中模式：歌词占据整个任务栏宽度
                offset += taskbarFrame.left;
                width += taskbarFrame.right;
                break;
            }
        }

        offset += state.margin_left;
        width -= state.margin_right + offset;
        RECT taskbarClientRect{};
        if (GetClientRect(Taskbar::getHWND(), &taskbarClientRect)) {
            const auto maximumOffset = std::max(0L, taskbarClientRect.right - width);
            offset = std::clamp(offset + state.horizontal_offset, 0L, maximumOffset);
        } else {
            offset += state.horizontal_offset;
        }
        height += taskbarFrame.bottom - taskbarFrame.top;

        LOG_WINDOW("update() - final position: offset=" + std::to_string(offset) + 
                 ", width=" + std::to_string(width) + 
                 ", height=" + std::to_string(height));

        BringWindowToTop(currentHwnd);
        MoveWindow(currentHwnd, offset, 0, width, height, false);
        RedrawWindow(currentHwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);

        LOG_WINDOW("update() - MoveWindow completed");
    }
};
