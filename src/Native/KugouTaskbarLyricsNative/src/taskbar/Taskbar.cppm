module;

#include <Windows.h>
#include <UIAutomation.h>
#include <wrl/client.h>
#include <thread>
#include <functional>

export module taskbar.Taskbar;

import taskbar.Handler;
import taskbar.Registry;

export class Taskbar {
public:
    typedef std::function<void()> Callback;

private:
    Microsoft::WRL::ComPtr<Handler> handler{};
    Microsoft::WRL::ComPtr<IUIAutomation> automation{};
    Microsoft::WRL::ComPtr<IUIAutomationElement> root{};
    HANDLE stopWatchEvent = nullptr;
    std::thread watchThread;
    bool comInitialized = false;

    auto createConditionByProperty(PROPERTYID propertyId, const wchar_t *value) const -> Microsoft::WRL::ComPtr<IUIAutomationCondition> {
        VARIANT var{};
        VariantInit(&var);
        var.vt = VT_BSTR;
        var.bstrVal = SysAllocString(value);
        Microsoft::WRL::ComPtr<IUIAutomationCondition> condition{};
        this->automation->CreatePropertyCondition(propertyId, var, &condition);
        VariantClear(&var);
        return condition;
    }

    // 新版 Windows 11 的托盘图标可能嵌套在多层容器中。找不到元素时返回空矩形。
    auto getDescendantBounds(IUIAutomationCondition *condition) const -> RECT {
        Microsoft::WRL::ComPtr<IUIAutomationElementArray> elements{};
        if (!condition || FAILED(this->root->FindAll(TreeScope_Descendants, condition, &elements)) || !elements) {
            return {};
        }

        RECT bounds{};
        int length = 0;
        elements->get_Length(&length);
        for (int i = 0; i < length; ++i) {
            Microsoft::WRL::ComPtr<IUIAutomationElement> element{};
            RECT rect{};
            if (SUCCEEDED(elements->GetElement(i, &element)) && element &&
                SUCCEEDED(element->get_CurrentBoundingRectangle(&rect)) && !IsRectEmpty(&rect)) {
                UnionRect(&bounds, &bounds, &rect);
            }
        }
        return bounds;
    }

public:
    Taskbar() {
        const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED | COINIT_DISABLE_OLE1DDE);
        this->comInitialized = SUCCEEDED(hr);
    }

    ~Taskbar() {
        this->shutdown();
        if (this->comInitialized) {
            CoUninitialize();
            this->comInitialized = false;
        }
    }

    auto shutdown() -> void {
        if (this->stopWatchEvent) {
            SetEvent(this->stopWatchEvent);
        }
        if (this->watchThread.joinable()) {
            this->watchThread.join();
        }
        if (this->stopWatchEvent) {
            CloseHandle(this->stopWatchEvent);
            this->stopWatchEvent = nullptr;
        }
        if (this->automation && this->root && this->handler) {
            this->automation->RemoveStructureChangedEventHandler(this->root.Get(), this->handler.Get());
        }
        this->handler.Reset();
        this->root.Reset();
        this->automation.Reset();
    }

    auto initialize() -> void {
        HRESULT hr = CoCreateInstance(CLSID_CUIAutomation, nullptr, CLSCTX_INPROC_SERVER, IID_IUIAutomation, &this->automation);
        if (FAILED(hr) || !this->automation) {
            return; // 创建 UI Automation 失败
        }

        HWND taskbarHwnd = Taskbar::getHWND();
        if (!taskbarHwnd) {
            return; // 找不到任务栏窗口
        }

        Microsoft::WRL::ComPtr<IUIAutomationElement> element{};
        hr = this->automation->ElementFromHandle(taskbarHwnd, &element);
        if (FAILED(hr) || !element) {
            return; // 无法从任务栏窗口创建元素
        }

        const auto condition = this->createConditionByProperty(UIA_ClassNamePropertyId, L"Windows.UI.Input.InputSite.WindowClass");
        if (!condition) {
            return; // 创建条件失败
        }

        hr = element->FindFirst(TreeScope_Children, condition.Get(), &this->root);
        if (FAILED(hr)) {
            this->root = nullptr; // 查找失败，确保 root 为空
        }
        // 注意：即使找不到 root 元素，也不算致命错误，继续运行
    }

    auto setListener(const Taskbar::Callback &callback) -> void {
        this->handler.Attach(new Handler(callback));
        // 只有在 root 和 automation 都有效时才添加事件监听器
        if (this->root && this->automation) {
            this->automation->AddStructureChangedEventHandler(this->root.Get(), TreeScope_Descendants, nullptr, this->handler.Get());
        }
        // 注册表监听受 stopWatchEvent 控制，退出时可干净 join。
        if (!this->watchThread.joinable()) {
            this->stopWatchEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            HANDLE stopEvent = this->stopWatchEvent;
            this->watchThread = std::thread([callback, stopEvent] {
                Registry::watchLoop(callback, stopEvent);
            });
        }
    }

    auto getRectForTaskList() const -> RECT {
        if (!this->root || !this->automation) return {};

        const auto start = this->createConditionByProperty(UIA_AutomationIdPropertyId, L"StartButton");
        const auto buttons = this->createConditionByProperty(UIA_ClassNamePropertyId, L"Taskbar.TaskListButtonAutomationPeer");
        Microsoft::WRL::ComPtr<IUIAutomationCondition> condition{};
        if (!start || !buttons || FAILED(this->automation->CreateOrCondition(start.Get(), buttons.Get(), &condition))) {
            return {};
        }
        return this->getDescendantBounds(condition.Get());
    }

    auto getRectForTrayFrame() const -> RECT {
        // 通知区窗口包含隐藏图标按钮等非 SystemTrayIcon 元素，优先取整个区域。
        const auto bar = Taskbar::getHWND();
        const auto tray = bar ? FindWindowExW(bar, nullptr, L"TrayNotifyWnd", nullptr) : nullptr;
        RECT rect{};
        if (tray && IsWindowVisible(tray) && GetWindowRect(tray, &rect) && !IsRectEmpty(&rect)) {
            return rect;
        }

        if (!this->root || !this->automation) return {};
        const auto icons = this->createConditionByProperty(UIA_AutomationIdPropertyId, L"SystemTrayIcon");
        return this->getDescendantBounds(icons.Get());
    }

    auto getRectForWidgetsButton() const -> RECT {
        RECT rect{};
        if (!this->root || !this->automation) {
            return rect;
        }
        try {
            if (Registry::isWidgetsEnabled()) {
                const auto condition = this->createConditionByProperty(UIA_AutomationIdPropertyId, L"WidgetsButton");
                if (!condition) {
                    return rect;
                }
                Microsoft::WRL::ComPtr<IUIAutomationElement> element{};
                this->root->FindFirst(TreeScope_Descendants, condition.Get(), &element);
                if (element) {
                    element->get_CurrentBoundingRectangle(&rect);
                }
            }
        } catch (...) {
            // 捕获任何异常，返回空矩形
        }
        return rect;
    }

    static auto getHWND() -> HWND {
        return FindWindow(L"Shell_TrayWnd", nullptr);
    }
};
