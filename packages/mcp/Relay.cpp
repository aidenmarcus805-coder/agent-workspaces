// SPDX-License-Identifier: MPL-2.0
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#include <wincrypt.h>
#include <string>
#include <cstdio>

static std::wstring env(const wchar_t* key) {
    wchar_t value[4096];
    DWORD n = GetEnvironmentVariableW(key,value,4096);
    return n && n < 4096 ? std::wstring(value,n) : L"";
}

static std::wstring pipeName(const std::wstring& root) {
    DWORD session = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session);
    std::wstring scope = root + L"|" + std::to_wstring(session) + L"|" +
        env(L"USERPROFILE") + L"|" + env(L"AGENT_WORKSPACES_DATA_DIR");
    UCHAR digest[32];
    if (BCryptHash(BCRYPT_SHA256_ALG_HANDLE,nullptr,0,reinterpret_cast<PUCHAR>(scope.data()),
        static_cast<ULONG>(scope.size()*sizeof(wchar_t)),digest,sizeof digest) != 0) ExitProcess(1);
    std::wstring name = L"AgentWorkspaces-";
    for (int i=0; i<16; ++i) {
        wchar_t hex[3];
        swprintf_s(hex,L"%02x",digest[i]);
        name += hex;
    }
    return name;
}

static HANDLE connectHost(const std::wstring& root, const std::wstring& name) {
    const auto pipe = L"\\\\.\\pipe\\" + name;
    auto connect = [&]() {
        return CreateFileW(pipe.c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED|SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr);
    };
    HANDLE handle = connect();
    if (handle != INVALID_HANDLE_VALUE) return handle;
    wchar_t node[MAX_PATH];
    DWORD length = SearchPathW(nullptr,L"node.exe",nullptr,MAX_PATH,node,nullptr);
    if (!length || length >= MAX_PATH) return INVALID_HANDLE_VALUE;
    std::wstring command = L"node.exe \"" + root + L"\\packages\\mcp\\service.cjs\" " + name;
    STARTUPINFOW startup{sizeof startup};
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(node,command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,
        root.c_str(),&startup,&process)) return INVALID_HANDLE_VALUE;
    CloseHandle(process.hThread);
    for (int i=0; i<350; ++i) {
        if (WaitForSingleObject(process.hProcess,20) != WAIT_TIMEOUT) break;
        handle = connect();
        if (handle != INVALID_HANDLE_VALUE) break;
    }
    CloseHandle(process.hProcess);
    return handle;
}

static DWORD transfer(HANDLE pipe, bool send, char* buffer, DWORD size) {
    OVERLAPPED op{};
    op.hEvent = CreateEventW(nullptr,TRUE,FALSE,nullptr);
    if (!op.hEvent) return 0;
    DWORD n=0;
    BOOL ok = send ? WriteFile(pipe,buffer,size,&n,&op) : ReadFile(pipe,buffer,size,&n,&op);
    if (!ok && GetLastError()==ERROR_IO_PENDING) ok=GetOverlappedResult(pipe,&op,&n,TRUE);
    CloseHandle(op.hEvent);
    return ok ? n : 0;
}

static DWORD WINAPI forwardInput(void* pipe) {
    char buffer[16384];
    DWORD n;
    while (ReadFile(GetStdHandle(STD_INPUT_HANDLE),buffer,sizeof buffer,&n,nullptr) && n) {
        if (transfer(pipe,true,buffer,n)!=n) break;
    }
    ExitProcess(0);
}

int wmain() {
    wchar_t path[32768];
    if (!GetModuleFileNameW(nullptr,path,32768)) return 1;
    std::wstring root(path);
    for (int i=0; i<2; ++i) root.resize(root.find_last_of(L'\\'));
    auto name = pipeName(root);
    auto agent = env(L"AGENT_WORKSPACES_AGENT_ID");
    if (agent.empty()) agent=env(L"CODEX_THREAD_ID");
    char utf8[720], base64[960]{};
    if (!agent.empty()) {
        int n=WideCharToMultiByte(CP_UTF8,0,agent.data(),static_cast<int>(agent.size()),utf8,sizeof utf8,nullptr,nullptr);
        DWORD len=sizeof base64;
        if (!n || !CryptBinaryToStringA(reinterpret_cast<BYTE*>(utf8),n,
            CRYPT_STRING_BASE64|CRYPT_STRING_NOCRLF,base64,&len)) return 1;
    }
    for (auto key : {L"CODEX_THREAD_ID",L"AGENT_WORKSPACES_AGENT_ID",L"AGENT_WORKSPACES_WORKSPACE",L"QUARTZ_WORKSPACE"})
        SetEnvironmentVariableW(key,nullptr);
    HANDLE gate=CreateMutexW(nullptr,FALSE,(L"Local\\"+name).c_str());
    DWORD wait=WaitForSingleObject(gate,10000);
    if (wait!=WAIT_OBJECT_0 && wait!=WAIT_ABANDONED) return 1;
    HANDLE pipe=connectHost(root,name);
    ReleaseMutex(gate);
    CloseHandle(gate);
    if (pipe==INVALID_HANDLE_VALUE) return 1;
    std::string header = std::to_string(GetCurrentProcessId()) + " " + base64 + "\n";
    if (transfer(pipe,true,header.data(),static_cast<DWORD>(header.size()))!=header.size()) return 1;
    HANDLE reader=CreateThread(nullptr,0,forwardInput,pipe,0,nullptr);
    if (!reader) return 1;
    CloseHandle(reader);
    char buffer[16384];
    while (DWORD n=transfer(pipe,false,buffer,sizeof buffer)) {
        DWORD written;
        if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE),buffer,n,&written,nullptr) || written!=n) return 1;
    }
    return 0;
}
