#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>

static int show_error(const wchar_t *message)
{
    MessageBoxW(NULL, message, L"MimiWire", MB_OK | MB_ICONERROR);
    return 1;
}

static const wchar_t *raw_arguments(void)
{
    // Windows treats the first token as the program name. Preserve everything after it.
    const wchar_t *tail = GetCommandLineW();
    BOOL quoted = FALSE;
    while (*tail != L'\0') {
        if (*tail == L'"') quoted = !quoted;
        else if (!quoted && (*tail == L' ' || *tail == L'\t')) break;
        ++tail;
    }
    return tail;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR arguments, int show)
{
    (void)instance;
    (void)previous;
    (void)arguments;
    (void)show;
    static wchar_t app_directory[32768], executable[32768], command[32768];
    DWORD length = GetModuleFileNameW(NULL, app_directory, ARRAYSIZE(app_directory));
    if (length == 0 || length >= ARRAYSIZE(app_directory))
        return show_error(L"Cannot locate the MimiWire folder. Please extract the portable ZIP and try again.");
    wchar_t *name = wcsrchr(app_directory, L'\\');
    if (name == NULL) return show_error(L"Cannot locate the MimiWire folder.");
    *name = L'\0';
    if (swprintf(app_directory + (name - app_directory), ARRAYSIZE(app_directory) - (size_t)(name - app_directory),
                 L"\\app") < 0 ||
        swprintf(executable, ARRAYSIZE(executable), L"%ls\\MimiWire.App.exe", app_directory) < 0)
        return show_error(L"The MimiWire folder path is too long.");
    DWORD attributes = GetFileAttributesW(executable);
    if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY))
        return show_error(L"找不到 app\\MimiWire.App.exe。请完整解压 MimiWire 便携版 ZIP，再双击 MimiWire.exe。");

    BOOL smoke = FALSE;
    int argc = 0;
    wchar_t **argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv == NULL) return show_error(L"Cannot read the MimiWire command line.");
    for (int i = 1; i < argc; ++i)
        if (wcsncmp(argv[i], L"--smoke-", 8) == 0) smoke = TRUE;
    LocalFree(argv);

    if (swprintf(command, ARRAYSIZE(command), L"\"%ls\"%ls", executable, raw_arguments()) < 0)
        return show_error(L"The MimiWire command line is too long.");
    STARTUPINFOW startup = { .cb = sizeof(startup) };
    PROCESS_INFORMATION process = { 0 };
    if (!CreateProcessW(executable, command, NULL, NULL, FALSE, 0, NULL, app_directory, &startup, &process))
        return show_error(L"无法启动 MimiWire。请重新解压便携版 ZIP 后再试。");
    CloseHandle(process.hThread);
    DWORD code = 0;
    if (smoke && (WaitForSingleObject(process.hProcess, INFINITE) != WAIT_OBJECT_0 ||
                  !GetExitCodeProcess(process.hProcess, &code))) code = 1;
    CloseHandle(process.hProcess);
    ExitProcess(code);
}
