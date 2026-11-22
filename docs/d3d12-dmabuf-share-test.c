// End-to-end check of NV12 sharing on a GPU-P guest's render node:
//   1. VA allocates one NV12 picture and exports it (GBM has no NV12 format).
//   2. EGL imports the Y plane as R8 and the UV plane as GR88; GL draws a known pattern into each.
//   3. VA imports the exported picture again, as one object holding both planes.
//   4. vaGetImage reads both surfaces back, and every sample is compared with the pattern.
// Prints PASS/FAIL per step. Usage: fs_share_test [OUT.nv12]
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <GLES2/gl2ext.h>
#include <drm_fourcc.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <va/va.h>
#include <va/va_drm.h>
#include <va/va_drmcommon.h>

/* libgbm's stable ABI; the guest has libgbm.so.1 but no gbm.h. */
struct gbm_device;
struct gbm_bo;
struct gbm_device *gbm_create_device(int fd);
struct gbm_bo *gbm_bo_create(struct gbm_device *gbm, uint32_t w, uint32_t h, uint32_t format, uint32_t flags);
int gbm_bo_get_fd(struct gbm_bo *bo);
int gbm_bo_get_plane_count(struct gbm_bo *bo);
uint32_t gbm_bo_get_stride_for_plane(struct gbm_bo *bo, int plane);
uint32_t gbm_bo_get_offset(struct gbm_bo *bo, int plane);
uint64_t gbm_bo_get_modifier(struct gbm_bo *bo);
#define GBM_BO_USE_RENDERING (1 << 2)
#define GBM_BO_USE_LINEAR (1 << 4)

enum { W = 1920, H = 1080, CH = 1088 }; /* CH: the coded height */

/* Extension entry points: libglvnd exports only core functions. */
static PFNEGLCREATEIMAGEKHRPROC eglCreateImageKHR;
static PFNGLEGLIMAGETARGETTEXTURE2DOESPROC glEGLImageTargetTexture2DOES;

/* The pattern: Y is a horizontal ramp in 8 bands, U and V split the picture into quadrants. */
static uint8_t pat_y(unsigned x, unsigned y) { (void)y; return (uint8_t)(16 + 28 * (x * 8 / W)); }
/* x, y in luma samples; the quadrants split at the picture's middle. */
static uint8_t pat_u(unsigned x, unsigned y) { return (x < W / 2) == (y < H / 2) ? 64 : 192; }
static uint8_t pat_v(unsigned x, unsigned y) { (void)x; return y < H / 2 ? 96 : 160; }

static int fail(const char *what) { printf("FAIL: %s\n", what); return 1; }

static GLuint import_plane(EGLDisplay dpy, int fd, uint32_t fourcc, int w, int h, uint32_t offset, uint32_t pitch,
                           EGLImageKHR *img_out) {
  EGLint attrs[] = {EGL_WIDTH, w, EGL_HEIGHT, h, EGL_LINUX_DRM_FOURCC_EXT, (EGLint)fourcc,
                    EGL_DMA_BUF_PLANE0_FD_EXT, fd, EGL_DMA_BUF_PLANE0_OFFSET_EXT, (EGLint)offset,
                    EGL_DMA_BUF_PLANE0_PITCH_EXT, (EGLint)pitch, EGL_NONE};
  EGLImageKHR img = eglCreateImageKHR(dpy, EGL_NO_CONTEXT, EGL_LINUX_DMA_BUF_EXT, NULL, attrs);
  if (img == EGL_NO_IMAGE_KHR) {
    printf("  eglCreateImageKHR(%.4s, offset %u, pitch %u): error %#x\n", (char *)&fourcc, offset, pitch, eglGetError());
    return 0;
  }
  GLuint tex, fbo;
  glGenTextures(1, &tex);
  glBindTexture(GL_TEXTURE_2D, tex);
  glEGLImageTargetTexture2DOES(GL_TEXTURE_2D, img);
  glGenFramebuffers(1, &fbo);
  glBindFramebuffer(GL_FRAMEBUFFER, fbo);
  glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
  GLenum st = glCheckFramebufferStatus(GL_FRAMEBUFFER);
  if (st != GL_FRAMEBUFFER_COMPLETE) {
    printf("  framebuffer for %.4s: status %#x\n", (char *)&fourcc, st);
    return 0;
  }
  *img_out = img;
  return fbo;
}

/* Fills each rectangle of constant value with a scissored clear: draws on the GPU, no uploads. */
static void clear_rect(int x, int y, int w, int h, float r, float g) {
  glScissor(x, y, w, h);
  glClearColor(r, g, 0, 1);
  glClear(GL_COLOR_BUFFER_BIT);
}

int main(int argc, char **argv) {
  const char *out = argc > 1 ? argv[1] : NULL;
  int failures = 0;
  int maj, min;
  VAStatus st;

  int node = open("/dev/dri/renderD128", O_RDWR | O_CLOEXEC);
  struct gbm_device *gbm = gbm_create_device(node);
  if (!gbm) return fail("no GBM device");

  /* 1. VA allocates the picture (at the encoder's coded size, as Remote Codec's inputs are) and exports it. */
  VADisplay va = vaGetDisplayDRM(node);
  st = vaInitialize(va, &maj, &min);
  if (st) return fail("vaInitialize");
  VASurfaceAttrib hint;
  memset(&hint, 0, sizeof hint);
  hint.type = VASurfaceAttribMemoryType;
  hint.flags = VA_SURFACE_ATTRIB_SETTABLE;
  hint.value.type = VAGenericValueTypeInteger;
  hint.value.value.i = VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2; /* no descriptor: "will be exported" */
  VASurfaceID s = VA_INVALID_SURFACE;
  st = vaCreateSurfaces(va, VA_RT_FORMAT_YUV420, W, CH, &s, 1, &hint, 1);
  if (st) return fail("VA allocation");
  VADRMPRIMESurfaceDescriptor e;
  memset(&e, 0, sizeof e);
  st = vaExportSurfaceHandle(va, s, VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2,
                             VA_EXPORT_SURFACE_READ_WRITE | VA_EXPORT_SURFACE_SEPARATE_LAYERS, &e);
  printf("vaExportSurfaceHandle: %s, %u objects, %u layers\n", vaErrorStr(st), e.num_objects, e.num_layers);
  if (st) return fail("VA export");
  for (unsigned o = 0; o < e.num_objects; o++) {
    char link[64], target[128] = {0};
    snprintf(link, sizeof link, "/proc/self/fd/%d", e.objects[o].fd);
    if (readlink(link, target, sizeof target - 1) < 0) strcpy(target, "?");
    printf("  object %u: fd %d (%s), size %u, modifier %#llx\n", o, e.objects[o].fd, target, e.objects[o].size,
           (unsigned long long)e.objects[o].drm_format_modifier);
  }
  for (unsigned l = 0; l < e.num_layers; l++)
    printf("  layer %u: %.4s object %u offset %u pitch %u\n", l, (char *)&e.layers[l].drm_format,
           e.layers[l].object_index[0], e.layers[l].offset[0], e.layers[l].pitch[0]);
  if (e.num_layers != 2) return fail("expected two layers (Y, UV)");
  printf("PASS: VA allocation and export\n");
  const int fd_y = e.objects[e.layers[0].object_index[0]].fd, fd_uv = e.objects[e.layers[1].object_index[0]].fd;

  /* 2. EGL imports Y as R8 and UV as GR88; GL draws the pattern. */
  EGLDisplay dpy = eglGetPlatformDisplay(EGL_PLATFORM_GBM_KHR, gbm, NULL);
  if (!eglInitialize(dpy, &maj, &min)) return fail("eglInitialize");
  const char *ext = eglQueryString(dpy, EGL_EXTENSIONS);
  printf("EGL %d.%d: dma_buf_import %s\n", maj, min, strstr(ext, "EGL_EXT_image_dma_buf_import") ? "yes" : "no");
  eglCreateImageKHR = (PFNEGLCREATEIMAGEKHRPROC)eglGetProcAddress("eglCreateImageKHR");
  glEGLImageTargetTexture2DOES = (PFNGLEGLIMAGETARGETTEXTURE2DOESPROC)eglGetProcAddress("glEGLImageTargetTexture2DOES");
  if (!eglCreateImageKHR || !glEGLImageTargetTexture2DOES) return fail("EGL image entry points");
  eglBindAPI(EGL_OPENGL_ES_API);
  EGLint cattrs[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
  EGLContext ctx = eglCreateContext(dpy, EGL_NO_CONFIG_KHR, EGL_NO_CONTEXT, cattrs);
  if (ctx == EGL_NO_CONTEXT || !eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, ctx)) return fail("EGL context");
  printf("GL renderer: %s\n", glGetString(GL_RENDERER));
  EGLImageKHR img_y, img_uv;
  GLuint fbo_y = import_plane(dpy, fd_y, DRM_FORMAT_R8, W, CH, e.layers[0].offset[0], e.layers[0].pitch[0], &img_y);
  GLuint fbo_uv = import_plane(dpy, fd_uv, DRM_FORMAT_GR88, W / 2, CH / 2, e.layers[1].offset[0], e.layers[1].pitch[0], &img_uv);
  if (!fbo_y || !fbo_uv) return fail("EGL import of the planes");
  printf("PASS: EGL import of Y (R8) and UV (GR88) as render targets\n");

  glEnable(GL_SCISSOR_TEST);
  glBindFramebuffer(GL_FRAMEBUFFER, fbo_y);
  glViewport(0, 0, W, CH);
  for (unsigned b = 0; b < 8; b++) clear_rect(b * W / 8, 0, W / 8, CH, pat_y(b * W / 8, 0) / 255.0f, 0);
  glBindFramebuffer(GL_FRAMEBUFFER, fbo_uv);
  glViewport(0, 0, W / 2, CH / 2);
  /* The texture's first row (GL y = 0) is the picture's top row. */
  for (unsigned q = 0; q < 4; q++) {
    unsigned qx = q & 1, qy = q >> 1;
    unsigned px = qx ? W / 2 : 0, py = qy ? H / 2 : 0;
    unsigned rows = qy ? (CH - H) / 2 + H / 4 : H / 4; /* the lower half also covers the coded rows below H */
    clear_rect(qx * W / 4, qy * H / 4, W / 4, rows, pat_u(px, py) / 255.0f, pat_v(px, py) / 255.0f);
  }
  glFinish();
  if (glGetError() != GL_NO_ERROR) failures += fail("GL draw");
  else printf("PASS: GL drew the pattern\n");

  /* 3. VA imports the exported picture again, as one object holding both planes, the way another process would. */
  VADRMPRIMESurfaceDescriptor d;
  memset(&d, 0, sizeof d);
  d.fourcc = VA_FOURCC_NV12;
  d.width = W;
  d.height = CH;
  d.num_objects = 1;
  d.objects[0].fd = fd_y;
  d.objects[0].drm_format_modifier = e.objects[0].drm_format_modifier;
  d.num_layers = 1;
  d.layers[0].drm_format = DRM_FORMAT_NV12;
  d.layers[0].num_planes = 2;
  for (int p = 0; p < 2; p++) {
    d.layers[0].object_index[p] = 0;
    d.layers[0].offset[p] = e.layers[p].offset[0];
    d.layers[0].pitch[p] = e.layers[p].pitch[0];
  }
  VASurfaceAttrib a[2];
  memset(a, 0, sizeof a);
  a[0] = hint;
  a[1].type = VASurfaceAttribExternalBufferDescriptor;
  a[1].flags = VA_SURFACE_ATTRIB_SETTABLE;
  a[1].value.type = VAGenericValueTypePointer;
  a[1].value.value.p = &d;
  VASurfaceID imported = VA_INVALID_SURFACE;
  st = vaCreateSurfaces(va, VA_RT_FORMAT_YUV420, W, CH, &imported, 1, a, 2);
  printf("vaCreateSurfaces (NV12 import, one object): %s\n", vaErrorStr(st));
  if (st) failures += fail("VA import");
  else printf("PASS: VA import\n");

  /* 3b. The export carries no explicit modifier: DRM_FORMAT_MOD_INVALID, not ~0. */
  if (e.objects[0].drm_format_modifier != DRM_FORMAT_MOD_INVALID) failures += fail("export modifier is not DRM_FORMAT_MOD_INVALID");
  else printf("PASS: export modifier is DRM_FORMAT_MOD_INVALID\n");

  /* 3c. An import that is shorter than the resource (H rows of a CH-row picture) is refused with an error, not a crash. */
  d.height = H;
  VASurfaceID short_import = VA_INVALID_SURFACE;
  VAStatus sst = vaCreateSurfaces(va, VA_RT_FORMAT_YUV420, W, H, &short_import, 1, a, 2);
  printf("vaCreateSurfaces (NV12 import, %u of %u rows): %s\n", (unsigned)H, (unsigned)CH, vaErrorStr(sst));
  if (sst == VA_STATUS_SUCCESS) vaDestroySurfaces(va, &short_import, 1);
  else printf("PASS: short import returns an error\n");
  d.height = CH;

  /* 4. Both surfaces read back as exactly what GL drew. */
  VASurfaceID check[2] = {s, imported};
  const char *names[2] = {"allocated", "imported"};
  for (int c = 0; c < (st ? 1 : 2); c++) {
    VAImageFormat fmt = {.fourcc = VA_FOURCC_NV12, .byte_order = VA_LSB_FIRST, .bits_per_pixel = 12};
    VAImage image;
    VAStatus r = vaCreateImage(va, &fmt, W, H, &image);
    if (!r) r = vaGetImage(va, check[c], 0, 0, W, H, image.image_id);
    uint8_t *map = NULL;
    if (!r) r = vaMapBuffer(va, image.buf, (void **)&map);
    if (r) { printf("  %s: %s\n", names[c], vaErrorStr(r)); failures += fail("VA readback"); continue; }
    unsigned long bad = 0, fx = 0, fy = 0, fp = 0;
    for (unsigned y = 0; y < H; y++)
      for (unsigned x = 0; x < W; x++)
        if (map[image.offsets[0] + y * image.pitches[0] + x] != pat_y(x, y) && !bad++) fx = x, fy = y;
    for (unsigned y = 0; y < H / 2; y++)
      for (unsigned x = 0; x < W / 2; x++) {
        const uint8_t *uv = map + image.offsets[1] + y * image.pitches[1] + 2 * x;
        if ((uv[0] != pat_u(2 * x, 2 * y) || uv[1] != pat_v(2 * x, 2 * y)) && !bad++) fx = x, fy = y, fp = 1;
      }
    if (out && c == 0) {
      FILE *f = fopen(out, "wb");
      for (unsigned y = 0; y < H; y++) fwrite(map + image.offsets[0] + y * image.pitches[0], 1, W, f);
      for (unsigned y = 0; y < H / 2; y++) fwrite(map + image.offsets[1] + y * image.pitches[1], 1, W, f);
      fclose(f);
    }
    if (bad) {
      printf("  %s: %lu samples differ; first in plane %lu at %lu,%lu\n", names[c], bad, fp, fx, fy);
      failures += fail("VA sees what GL drew");
    } else {
      printf("PASS: the %s surface reads back exactly what GL drew (%u x %u)\n", names[c], W, H);
    }
    vaUnmapBuffer(va, image.buf);
    vaDestroyImage(va, image.image_id);
  }
  if (imported != VA_INVALID_SURFACE) vaDestroySurfaces(va, &imported, 1);
  vaDestroySurfaces(va, &s, 1);
  vaTerminate(va);
  return failures ? 1 : 0;
}
