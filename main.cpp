// Entry point: starts the telemetry service and waits until it is stopped
// (Ctrl+C, closing the console window, logoff or shutdown).
//
// Usage: telemetry_service.exe [port]     (default port 5005)

#include "TelemetryService.h"

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <iostream>
#include <string>
#include <thread>

static std::string readPasswordPipe(const std::string& name) {
    std::string path = "\\\\.\\pipe\\" + name;
    HANDLE pipe = CreateFileA(path.c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE) return {};

    std::string password;
    char buf[256];
    DWORD read = 0;
    while (ReadFile(pipe, buf, sizeof buf, &read, nullptr) && read > 0)
        password.append(buf, read);
    CloseHandle(pipe);
    return password;
}

int main(int argc, char* argv[]) {
    std::uint16_t port = 5005;
    std::string pipeName;
    for (int i = 1; i < argc; ++i) {
        std::string arg = argv[i];
        if (arg == "--password-pipe" && i + 1 < argc) pipeName = argv[++i];
        else port = static_cast<std::uint16_t>(std::atoi(argv[i]));
    }

    std::string password = pipeName.empty() ? std::string{} : readPasswordPipe(pipeName);

    TelemetryService service;

    try {
        service.initialization(port, password);
        std::fill(password.begin(), password.end(), '\0');
    } catch (const std::exception& e) {
        // Covers both the tunnel and the receiver. Tunnel errors are usually
        // "not running as Administrator" or "wireguard.dll not next to the .exe".
        std::cerr << "Startup failed: " << e.what() << "\n";
        return 1;
    }

    std::cout << "Listening on UDP port " << port << " (Ctrl+C to quit)\n";

    // The close handler registered by the service calls shutdown(),
    // which makes running() false and lets us leave this loop.
    while (service.running()) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }

    std::cout << "Stopped.\n";
    return 0;
}
