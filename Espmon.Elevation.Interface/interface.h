// htcw_buffers protocol definition
enum ElevatedCommand
{
    InstallService = 1,
    UninstallService,
    InstalledCheck,
    StartService,
    StopService,
    StartedCheck,
    Shutdown,
    // Runs a downloaded Installer.exe (an update) elevated. The helper copies it
    // somewhere only administrators can write, checks its SHA-256, starts it and
    // answers right away without waiting for it to finish.
    RunInstaller
};
struct InstalledCheck {
    // returns Success if installed, otherwise not
};
struct StartedCheck {
    // returns Success if started, otherwise not
};
struct InstallRequest {
    // The service keeps its data next to its exe now; nothing to pass.
};
struct RequestResponse {
    bool Succeeded;
    uint32_t ErrorCode;
    wchar_t Message[256];

};
struct UninstallRequest {
};
struct StartRequest {

};

struct StopRequest {

};
struct ShutdownRequest {

};
struct RunInstallerRequest {
    // Full path of the downloaded Installer.exe.
    wchar_t Path[1024];
    // SHA-256 of that file as 64 hex digits. The helper refuses to run the file
    // unless its own copy hashes to this.
    wchar_t Sha256[72];
};
