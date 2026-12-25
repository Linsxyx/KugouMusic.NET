#include <Windows.h>
#include <cstdlib>
#include <iostream>
#include <string>
#include <vector>

import plugin.Config;
import plugin.Plugin;

auto splitTabs(const std::string &line) -> std::vector<std::string> {
    std::vector<std::string> fields;
    size_t start = 0;
    while (true) {
        const auto separator = line.find('\t', start);
        if (separator == std::string::npos) {
            fields.emplace_back(line.substr(start));
            break;
        }
        fields.emplace_back(line.substr(start, separator - start));
        start = separator + 1;
    }
    return fields;
}

auto applyUpdate(const std::string &line) -> void {
    const auto fields = splitTabs(line);
    if (fields.size() < 15 || fields[0] != "U") return;
    const auto layoutChanged = applyPipeUpdate(fields);
    if (layoutChanged) Plugin::updateLayout();
    Plugin::refresh();
}

auto WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) -> int {
    const HRESULT comHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED | COINIT_DISABLE_OLE1DDE);
    auto &plugin = Plugin::getInstance();
    if (!plugin.hasSingleInstanceLock()) {
        if (SUCCEEDED(comHr)) {
            CoUninitialize();
        }
        return 1;
    }

    std::string line;
    while (std::getline(std::cin, line)) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        applyUpdate(line);
    }

    Plugin::shutdown();
    if (SUCCEEDED(comHr)) {
        CoUninitialize();
    }
    return 0;
}
