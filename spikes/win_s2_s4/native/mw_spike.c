#include <stdint.h>

__declspec(dllexport) int32_t mw_spike_add(int32_t a, int32_t b)
{
    return (int32_t)((uint32_t)a + (uint32_t)b);
}

__declspec(dllexport) uint32_t mw_spike_abi_ver(void)
{
    return 1;
}
