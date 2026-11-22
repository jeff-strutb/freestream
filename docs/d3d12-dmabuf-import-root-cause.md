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

- Whether `CreateSharedHandle` on a resource in a `D3D12_HEAP_FLAG_SHARED` heap returns an fd that
  `OpenSharedHandle` accepts on this guest. Answered by the fix below: it does.
- Not covered: CPU access to such a buffer (`mmap` of the fd). Remote Codec only needs GPU access.

## The fix (approved by Jeff: D3D12 shared handles on render nodes)

These changes are in `mesa-26.0.8-d3d12-kms.patch`:

- **The KMS winsys keeps its display-target path only on a primary node.** `kms_dri_create_winsys` sets `kms` for
  a primary node and a new `render_node` flag for a render node (`drmGetNodeTypeFromFd`). On a render node, shared
  resources keep `D3D12_HEAP_FLAG_SHARED`, and the screen reports `DRM_PRIME_CAP_IMPORT | DRM_PRIME_CAP_EXPORT`.
  The compositor's card-node path doesn't change.
- **Export.** `d3d12_resource_get_handle(FD)` returns the D3D12 shared handle (`anon_inode:dxgresource`). On a
  render node it also reports each plane's row pitch and its byte offset from the start of the resource, taken
  from `GetCopyableFootprints` starting at subresource 0. `d3d12_resource_get_param` reports the same values,
  which GBM and VA's export use. The old values described d3d12's staging buffer: an NV12 UV pitch of 3840 instead
  of 2048.
- **Import of one plane.** EGL imports each plane on its own, so on a render node `d3d12_resource_from_handle`
  maps a one-plane format at a byte offset into a planar resource to the plane at that offset (R8 for Y, R8G8 for
  UV).
- **VA import.** On Linux, a `DRM_PRIME_2` import with one object goes to d3d12's `video_buffer_from_handle`, as
  the Windows path does. Planes put together by `vl_video_buffer` can't be encoded by d3d12.

GBM can't allocate NV12 on any driver: `gbm_dri_visuals_table` has no NV12. So the picture is allocated by VA
(`vaCreateSurfaces` with a `DRM_PRIME_2` export hint, at the coded size) and exported with
`vaExportSurfaceHandle`. EGL imports its planes, GL draws into them, and VA encodes the same surface.

## Verified on .25 (2026-11-21)

Built with the branch's patch into `~/fs-dmabuf/install`, with `build-desktop.sh`'s configure options and Ubuntu's
patches. The test ran against it through `LD_LIBRARY_PATH`; `/opt/mesa-gpupvm` was untouched. The test,
`d3d12-dmabuf-share-test.c` in this folder, reported:

- VA allocates a 1920x1088 NV12 surface and exports one object (`anon_inode:dxgresource`, 3342208 bytes): Y at
  offset 0 with pitch 2048, UV at offset 2228224 with pitch 2048.
- EGL (`D3D12 (AMD Radeon RX 7900 XTX)`) advertises `EGL_EXT_image_dma_buf_import`. It imports Y as R8 and UV as
  GR88, and both are complete framebuffers.
- GL draws a test pattern into both planes with scissored clears.
- VA imports the exported object again as one NV12 surface.
- `vaGetImage` on the allocated surface and on the imported one returns every Y, U and V sample of the 1920x1080
  picture exactly as drawn.

Encode, verified by the Remote Codec build session against this build (Remote Codec `claude/yuv444-901133`
5000e28 and 66c9c4a). Using this flow, a Main and an Aux 4:4:4 session encoded H.264 and HEVC at 1080p/150 Mbps
and 1440p/75 Mbps. The decoded views matched the CPU reference at 48-54 dB. Recombined chroma came in at 41-43 dB,
against 18.5 dB for 4:2:0. The aux view was re-imported into a second VA display as one object and encoded there.

Problems found during that run:

- **Fixed.** A `DRM_PRIME_2` import whose height is less than the resource's (1080 for a 1088-row surface)
  segfaulted. `d3d12_resource_from_handle` rightly refuses the mismatched height, and
  `d3d12_video_buffer_create_impl`'s error path then calls `d3d12_video_buffer_destroy`. That function read
  `texture->base.b.array_size` before checking whether `texture` was NULL. It now checks first, and the import
  returns `VA_STATUS_ERROR_ALLOCATION_FAILED`.
- **Fixed.** `d3d12_resource_get_handle(FD)` set the modifier to `~0ull`, which VA's export passes on. That value
  is not `DRM_FORMAT_MOD_INVALID` (`0x00ffffffffffffff`), and EGL rejects an import that passes it
  (`EGL_BAD_MATCH`). Nothing in d3d12 reads that value for FD handles: the modifiers 1 and 2 it does check apply
  only to `D3D12_RES` handles. The fd is a D3D12 shared handle whose memory layout D3D12 chooses, so it has no
  explicit modifier, and on Linux it now reports `DRM_FORMAT_MOD_INVALID`. `LINEAR` would be false.
- **Open.** VA allocates NV12 with its height rounded up to 16 (`d3d12_video_buffer_create_impl`), so a 1080-row
  surface is a 1088-row resource. The export reports the surface size (1080), and d3d12 refuses an import of any
  other height than the resource's, so an importer has to take the row count from the chroma offset divided by
  the pitch.

The test above was extended to check both fixes, and passes against the rebuilt driver: the exported modifier is
`DRM_FORMAT_MOD_INVALID`, and a 1080-row import of the 1088-row picture returns an error. Remote Codec's probe was
run again against the rebuilt driver (790cc8f): H.264 and HEVC at 1080p/150 Mbps gave the same results as before
(recombined chroma 42.7-42.8 dB, 2.3-2.6 ms a frame to pack and start the encode), and its encoder reports packed
4:4:4 available for both codecs.

Not yet run:

- A live Remote Codec host session. The service loads `/opt/mesa-gpupvm`, so this build has to be installed
  system-wide first.
- A Wayland client in a desktop session. GNOME ignores vgem, so clients should get the Hyper-V card node, whose
  path this change leaves alone. No desktop session was signed in to check.
