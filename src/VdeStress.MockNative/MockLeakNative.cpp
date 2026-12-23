#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdlib>
#include <cstring>
#include <vector>
#include <mutex>

namespace {
    std::mutex g_mtx;
    std::vector<void*> g_heapLeaks;
    std::vector<void*> g_virtualLeaks;
    std::vector<HANDLE> g_handleLeaks;
    std::vector<void*> g_toolBlockBuffers;
}

extern "C" {

// Simulates VDE ToolBlock lifecycle-bound native working memory (freed on Dispose)
__declspec(dllexport) void __stdcall Native_AllocateToolBlockWorkingSet(size_t bytes) {
    if (bytes == 0) return;
    void* p = VirtualAlloc(nullptr, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (p) {
        // Touch every 4KB page so it commits into private working set & commit charge
        volatile char* c = static_cast<volatile char*>(p);
        for (size_t i = 0; i < bytes; i += 4096) {
            c[i] = static_cast<char>((i >> 12) & 0xFF);
        }
        std::lock_guard<std::mutex> lk(g_mtx);
        g_toolBlockBuffers.push_back(p);
    }
}

__declspec(dllexport) void __stdcall Native_FreeToolBlockWorkingSet() {
    std::lock_guard<std::mutex> lk(g_mtx);
    for (void* p : g_toolBlockBuffers) {
        VirtualFree(p, 0, MEM_RELEASE);
    }
    g_toolBlockBuffers.clear();
}

// Intentionally leaks on Windows Process Heap (detected by Heap32, UMDH, and ETW Heap)
__declspec(dllexport) size_t __stdcall Native_LeakHeapBytes(size_t bytes, int blockCount) {
    if (bytes == 0) return 0;
    if (blockCount <= 0) blockCount = 1;
    size_t perBlock = bytes / static_cast<size_t>(blockCount);
    if (perBlock < 64) perBlock = 64;
    HANDLE hHeap = GetProcessHeap();
    size_t total = 0;
    std::lock_guard<std::mutex> lk(g_mtx);
    for (int i = 0; i < blockCount; ++i) {
        void* p = HeapAlloc(hHeap, 0, perBlock);
        if (p) {
            volatile char* c = static_cast<volatile char*>(p);
            for (size_t off = 0; off < perBlock; off += 4096) {
                c[off] = static_cast<char>(0xA5);
            }
            c[perBlock - 1] = 0x5A;
            g_heapLeaks.push_back(p);
            total += perBlock;
        }
    }
    return total;
}

// Intentionally leaks via direct VirtualAlloc (bypasses Windows Heap / UMDH; caught by VirtualQueryEx + ETW VirtualAlloc)
__declspec(dllexport) size_t __stdcall Native_LeakVirtualAllocBytes(size_t bytes) {
    if (bytes == 0) return 0;
    void* p = VirtualAlloc(nullptr, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!p) return 0;
    volatile char* c = static_cast<volatile char*>(p);
    for (size_t off = 0; off < bytes; off += 4096) {
        c[off] = static_cast<char>(0x5C);
    }
    std::lock_guard<std::mutex> lk(g_mtx);
    g_virtualLeaks.push_back(p);
    return bytes;
}

// Intentionally leaks Win32 Event handles (caught by HandleCount + NtQuerySystemInformation Handles Diff)
__declspec(dllexport) int __stdcall Native_LeakHandles(int count) {
    if (count <= 0) return 0;
    int created = 0;
    std::lock_guard<std::mutex> lk(g_mtx);
    for (int i = 0; i < count; ++i) {
        HANDLE h = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (h) {
            g_handleLeaks.push_back(h);
            ++created;
        }
    }
    return created;
}

// Normal scratch work that allocates and cleanly frees native memory
__declspec(dllexport) double __stdcall Native_CleanWorkCycle(int workMs, size_t scratchBytes) {
    if (scratchBytes > 0) {
        void* p = malloc(scratchBytes);
        if (p) {
            memset(p, 0x33, scratchBytes);
            free(p);
        }
    }
    LARGE_INTEGER freq, t0, t1;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);
    volatile double acc = 1.0;
    double targetSec = workMs / 1000.0;
    for (;;) {
        for (int k = 0; k < 2000; ++k) {
            acc = acc * 1.0000001 + 0.0000003;
            if (acc > 1e9) acc = 1.0;
        }
        QueryPerformanceCounter(&t1);
        double elapsed = static_cast<double>(t1.QuadPart - t0.QuadPart) / static_cast<double>(freq.QuadPart);
        if (elapsed >= targetSec) break;
    }
    return acc;
}

// Simulates an uncatchable native C++ Access Violation (0xC0000005)
__declspec(dllexport) void __stdcall Native_TriggerAccessViolation() {
    volatile int* badPtr = reinterpret_cast<volatile int*>(0x0000000000000010ULL);
    *badPtr = 42;
}

// Simulates a native hang inside C++ code
__declspec(dllexport) void __stdcall Native_HangForever() {
    for (;;) {
        Sleep(1000);
    }
}

// Diagnostic counters of what this native DLL intentionally retained (for unit verification)
__declspec(dllexport) void __stdcall Native_GetStats(size_t* heapBlocks, size_t* virtualBlocks, size_t* handles, size_t* tbBlocks) {
    std::lock_guard<std::mutex> lk(g_mtx);
    if (heapBlocks) *heapBlocks = g_heapLeaks.size();
    if (virtualBlocks) *virtualBlocks = g_virtualLeaks.size();
    if (handles) *handles = g_handleLeaks.size();
    if (tbBlocks) *tbBlocks = g_toolBlockBuffers.size();
}

} // extern "C"
