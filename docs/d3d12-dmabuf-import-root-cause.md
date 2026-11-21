# Why NV12 buffers can't be shared between GL and VA-API on a GPU-P Linux guest

Investigated 2026-11-21 on strutb@192.168.1.25 (Ubuntu 26.04, RX 7900 XTX via GPU-P), Mesa 26.0.8 with
`mesa-26.0.8-d3d12-kms.patch` (main 5951cd8) installed in `/opt/mesa-gpupvm`.

## What was reported

Remote Codec's `rc_vaapi_nv12_probe` allocated an NV12 picture as GBM R8 + GR88 buffers on `/dev/dri/renderD128`
(vgem, the guest's only render node) and imported them into VA-API with `vaCreateSurfaces(DRM_PRIME_2)`. That
failed with "invalid parameter" for H.264 and HEVC. The working theory was that d3d12 refuses dmabuf import.

## What actually happens

Every step was checked with gdb (`gdb.FinishBreakpoint` on the functions named) and a minimal C test
(`gbm_bo_create` + `gbm_bo_get_fd`, then a `vaCreateSurfaces` NV12 import, then a VA surface export).

1. **GBM can't export the buffers: `gbm_bo_get_fd()` returns -1 for both.**
   - GBM always requests a shareable image (`gbm_dri.c:932`, `__DRI_IMAGE_USE_SHARE`), so the resource gets
     `PIPE_BIND_SHARED` (`dri2.c:985`).
   - The KMS patch treats any `SCANOUT` or `SHARED` resource on a KMS winsys as a compositor buffer
     (`kms_buffer` in `d3d12_resource.cpp` `init_texture`). It drops `D3D12_HEAP_FLAG_SHARED` and pairs the
     texture with a KMS dumb buffer instead.
   - The winsys sits on the vgem *render* node, where `DRM_IOCTL_MODE_CREATE_DUMB` isn't allowed. The log shows
     `KMS: DRM_IOCTL_MODE_CREATE_DUMB failed: Permission denied`, `kms_sw_displaytarget_create` returns NULL, and
     `res->dt` stays NULL.
   - `d3d12_resource_get_handle` then can't use the dumb-buffer branch (no `dt`) and falls through to
     `CreateSharedHandle`. That fails because the heap isn't shared. It returns false for both `KMS` (type 1) and
     `FD` (type 2) handles, so `dri2_query_image` reports no fd.

2. **The "invalid parameter" comes from Remote Codec, not Mesa.**
   - With `fd[0] == -1`, Remote Codec's `nv12_image()` rejects the picture, and `submit()` falls through to its
     BGRA `import()`.
   - That path calls `vaCreateSurfaces(VA_RT_FORMAT_RGB32, ...)`, caught in gdb as format `0x20000`, with fourcc
     BGRA and two planes. VA's `surface_from_prime` expects one plane for BGRA and returns
     `VA_STATUS_ERROR_INVALID_PARAMETER`. The NV12 import was never attempted.

3. **An NV12 import of these buffers fails in d3d12.**
   - Making the NV12 call directly gives `VA_STATUS_ERROR_ALLOCATION_FAILED`.
   - `d3d12_resource_from_handle` treats an `FD` handle as a D3D12 shared handle (`OpenSharedHandle`), and there
     is no valid fd to open.

4. **VA's own surfaces can't be exported either.**
   - `vaCreateSurfaces(NV12, DRM_PRIME_2, no descriptor)` means "will be exported" and sets `PIPE_BIND_SHARED`.
   - The VA driver's d3d12 screen uses the same KMS winsys on the same render node, so the dumb buffer again fails
     (`bind 0x10100a`, 1920x1088) and `vaExportSurfaceHandle` returns `VA_STATUS_ERROR_INVALID_SURFACE`.

5. **EGL can't import, for a separate reason.**
   - `caps->dmabuf` is `DRM_PRIME_CAP_EXPORT` only (set by the patch), so EGL never offers dmabuf import.
   - Even if it did, a KMS dumb buffer is guest RAM, and d3d12's import (`OpenSharedHandle`) only opens D3D12
     shared handles.

## Root cause

On a render node, the KMS patch's display-target path can't work: dumb buffers can't be created there. Yet it
still removes the D3D12 shared heap that d3d12's own export and import rely on. So on GPU-P Linux, no buffer
allocated through GBM or VA can be handed between processes or APIs: export returns nothing, and import has
nothing to open.

## Unknowns

- Not yet shown on this guest: whether `CreateSharedHandle` on a resource in a `D3D12_HEAP_FLAG_SHARED` heap
  returns an fd that `OpenSharedHandle` accepts. Stock Mesa's d3d12 export and import on WSL rely on exactly
  that, but it hasn't run on this guest.
- Not covered: CPU access to such a buffer (`mmap` of the fd). Remote Codec only needs GPU access.
