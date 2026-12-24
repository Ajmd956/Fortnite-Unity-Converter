#include <windows.h>
#include <wchar.h>

#define TITLE L"Fortnite Unity Converter"
#define LEN 32768

static int fail(const wchar_t *text)
{
    MessageBoxW(NULL, text, TITLE, MB_OK | MB_ICONWARNING);
    return 1;
}

static int exists(const wchar_t *root, const wchar_t *file)
{
    static wchar_t path[LEN];
    _snwprintf(path, LEN - 1, L"%ls\\%ls", root, file);
    return GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR args, int show)
{
    static wchar_t root[LEN], system[MAX_PATH], shell[LEN], command[LEN];
    STARTUPINFOW startup = { sizeof(startup) };
    PROCESS_INFORMATION process;
    DWORD code = 1;
    wchar_t *slash;

    DWORD length = GetModuleFileNameW(NULL, root, LEN);
    if (length == 0 || length >= LEN) return fail(L"Setup could not find its own folder.");
    slash = wcsrchr(root, L'\\');
    if (slash) *slash = 0;

    if (!exists(root, L"app\\build.ps1") || !exists(root, L"app\\package.json"))
        return fail(L"Setup.exe must sit next to the \"app\" folder.\n\nIf you opened it from inside a zip, extract the whole zip first.\n\nNothing was changed.");

    GetSystemDirectoryW(system, MAX_PATH);
    _snwprintf(shell, LEN - 1, L"%ls\\WindowsPowerShell\\v1.0\\powershell.exe", system);
    _snwprintf(command, LEN - 1, L"\"%ls\" -NoProfile -ExecutionPolicy Bypass -File \"%ls\\app\\build.ps1\"%ls",
               shell, root, _wcsicmp(args, L"clean") == 0 ? L"" : L" -Keep");

    if (!CreateProcessW(shell, command, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, root, &startup, &process))
        return fail(L"Setup could not start Windows PowerShell, which it needs to build the app.");

    AllowSetForegroundWindow(process.dwProcessId);
    WaitForSingleObject(process.hProcess, INFINITE);
    GetExitCodeProcess(process.hProcess, &code);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return (int)code;
}
