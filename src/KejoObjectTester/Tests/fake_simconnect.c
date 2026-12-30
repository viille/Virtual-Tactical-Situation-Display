/* A stand-in for SimConnect.dll: it answers the calls of the tester with one ambulance and one boat. */
#include <stdint.h>
#include <stdio.h>
#include <string.h>
typedef struct { double lat, lon, alt, pitch, bank, hdg; uint32_t ground, speed; } Init;
static struct { uint32_t size; uint8_t data[2048]; } q[64];
static int head, tail; static uint32_t packet;
static uint8_t *push(uint32_t size, uint32_t id) { uint8_t *d = q[tail % 64].data; memset(d, 0, 2048); q[tail++ % 64].size = size; ((uint32_t *)d)[0] = size; ((uint32_t *)d)[2] = id; return d; }
static void place(uint32_t req, uint32_t obj, double lat, double lon) { uint8_t *d = push(40 + 56, 8); uint32_t *n = (uint32_t *)d; n[3] = req; n[4] = obj; double v[7] = { lat, lon, 180, 90, 179, 0, 0 }; memcpy(d + 40, v, 56); }
int SimConnect_Open(void **h, const char *n, void *w, uint32_t e, void *x, uint32_t c) { *h = (void *)1; return 0; }
int SimConnect_Close(void *h) { puts("FAKE close"); fflush(stdout); return 0; }
int SimConnect_GetNextDispatch(void *h, void **d, uint32_t *s) { if (head == tail) return 0x80004005; *d = q[head % 64].data; *s = q[head++ % 64].size; return 0; }
int SimConnect_GetLastSentPacketID(void *h, uint32_t *id) { *id = packet; return 0; }
int SimConnect_AddToDataDefinition(void *h, uint32_t d, const char *n, const char *u, uint32_t t, float e, uint32_t i) { packet++; return 0; }
int SimConnect_RequestDataOnSimObject(void *h, uint32_t r, uint32_t d, uint32_t o, uint32_t p, uint32_t f, uint32_t a, uint32_t b, uint32_t c) {
  packet++; place(r, o, 60, 25); if (o) place(r, o, 60.0001, 25); return 0; }
int SimConnect_SetDataOnSimObject(void *h, uint32_t d, uint32_t o, uint32_t f, uint32_t c, uint32_t s, const int *v) { packet++; printf("FAKE disable %u = %d\n", o, *v); fflush(stdout); return 0; }
int SimConnect_EnumerateSimObjectsAndLiveries(void *h, uint32_t r, uint32_t t) {
  packet++; uint8_t *d = push(28 + 512, 38); uint32_t *n = (uint32_t *)d; n[3] = r; n[4] = 1; n[5] = 0; n[6] = 1;
  strcpy((char *)d + 28, t == 5 ? "Test Ambulance" : "Test Boat"); strcpy((char *)d + 28 + 256, "White"); return 0; }
int SimConnect_AICreateSimulatedObject_EX1(void *h, const char *t, const char *l, Init p, uint32_t r) {
  packet++; printf("FAKE create %s/%s %.5f %.5f ground=%u\n", t, l, p.lat, p.lon, p.ground); fflush(stdout);
  if (strstr(t, "Boat")) { uint32_t *n = (uint32_t *)push(24, 1); n[3] = 22; n[4] = packet; return 0; }
  uint32_t *n = (uint32_t *)push(20, 12); n[3] = r; n[4] = 777; return 0; }
int SimConnect_AIRemoveObject(void *h, uint32_t o, uint32_t r) { packet++; printf("FAKE remove %u\n", o); fflush(stdout); return 0; }
