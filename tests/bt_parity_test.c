// bt_parity_test.c: Host-side tests exercising the real AmtPtpHidFilter
// (Device.c, Hid.c, Input.c) under wdf_shims to verify Bluetooth parity with USB:
//   - Default IsButtonReportOn/IsSurfaceReportOn = TRUE on device creation
//   - REPORTID_FUNCSWITCH storage and buffer-size validation in PtpFilterSetHidFeatures
//   - Selective button/surface reporting gating in PtpFilterInputParseMT2Report
//   - Settings-generation pointer-lock reset in PtpFilterInputParseMT2Report (BUG-4)
//   - End-to-end BUG-2 (upper X/Y clamp) and BUG-3a (3rd-finger lock protection) via BT Input.c

#include <Driver.h>

#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// ============================================================================
// Minimal mock KMDF runtime for Hid.c + Input.c + Device.c (with real locks)
// ============================================================================

struct _MOCK_OBJECT {
	int kind;
	PVOID context;
	PVOID parent;
	PVOID buffer;
	SIZE_T bufferSize;
	SIZE_T info;
	NTSTATUS status;
	IRP irp;
	WDF_REQUEST_PARAMETERS params;
	BOOLEAN completed;
	BOOLEAN requeued;
	pthread_mutex_t mutex;
	BOOLEAN mutexInitialized;
};

static int g_Checks = 0;
static int g_Failures = 0;

#define CHECK(cond, ...) \
	do { \
		g_Checks++; \
		if (!(cond)) { \
			g_Failures++; \
			fprintf(stderr, "FAIL [%s:%d]: ", __FILE__, __LINE__); \
			fprintf(stderr, __VA_ARGS__); \
			fprintf(stderr, "\n"); \
		} \
	} while (0)

#define CHECK_EQ_U32(actual, expected, label) \
	CHECK((UINT32)(actual) == (UINT32)(expected), \
		"%s: actual=%u (0x%x), expected=%u (0x%x)", \
		(label), (unsigned)(actual), (unsigned)(actual), \
		(unsigned)(expected), (unsigned)(expected))

const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL = { 0, 0, NULL };

static struct _MOCK_OBJECT g_DriverObj;
static DRIVER_CONTEXT g_DriverCtx;
static struct _MOCK_OBJECT g_DeviceObj;
static DEVICE_CONTEXT g_DeviceCtx;
static DEVICE_OBJECT g_WdmDevObj;
static struct _MOCK_OBJECT g_SpinLocks[16];
static int g_SpinLockCount = 0;
static struct _MOCK_OBJECT g_HapticLockObj;
static struct _MOCK_OBJECT g_SettingsLockObj;
static struct _MOCK_OBJECT g_DummyTimer;
static struct _MOCK_OBJECT g_DummyWorkItem;
static struct _MOCK_OBJECT g_DummyLookaside;
static struct _MOCK_OBJECT g_DummyQueue;

static pthread_mutex_t g_MockStateMutex = PTHREAD_MUTEX_INITIALIZER;
static WDFREQUEST g_NextHidReadRequest = NULL;
static int g_CompletedCount = 0;
static int g_RequeuedCount = 0;
static ULONGLONG g_MockNowMs = 100ULL;
static int g_TimerStartCount = 0;
static int g_TimerStopCount = 0;
static int g_WorkItemEnqueueCount = 0;

// Deterministic pause hook triggered right after InputStateLock is released
// (after PtpFilterInputParseMT2Report samples IsSurfaceReportOn and decodes
// contacts, before it acquires ThreeFingerDragLock).
static pthread_mutex_t g_PauseMutex = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_PauseCond = PTHREAD_COND_INITIALIZER;
static BOOLEAN g_PauseOnInputStateUnlock = FALSE;
static BOOLEAN g_FramePaused = FALSE;
static BOOLEAN g_AllowFrameResume = FALSE;

static struct _MOCK_OBJECT *AllocMockLock(VOID)
{
	struct _MOCK_OBJECT *obj = &g_SpinLocks[g_SpinLockCount++];
	memset(obj, 0, sizeof(*obj));
	pthread_mutex_init(&obj->mutex, NULL);
	obj->mutexInitialized = TRUE;
	return obj;
}

PVOID MockGetContext(WDFOBJECT obj)
{
	return obj ? obj->context : NULL;
}

WDFDRIVER WdfGetDriver(VOID) { return &g_DriverObj; }
WDFDRIVER WdfDeviceGetDriver(WDFDEVICE dev) { UNREFERENCED_PARAMETER(dev); return &g_DriverObj; }
WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM wi) { UNREFERENCED_PARAMETER(wi); return &g_DeviceObj; }
WDFDEVICE WdfTimerGetParentObject(WDFTIMER t) { UNREFERENCED_PARAMETER(t); return &g_DeviceObj; }
WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE q) { UNREFERENCED_PARAMETER(q); return &g_DeviceObj; }
WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT f) { UNREFERENCED_PARAMETER(f); return &g_DeviceObj; }

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT init, WDF_PNPPOWER_EVENT_CALLBACKS *cb)
{
	UNREFERENCED_PARAMETER(init);
	UNREFERENCED_PARAMETER(cb);
}

NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *init, PWDF_OBJECT_ATTRIBUTES attrs, WDFDEVICE *dev)
{
	UNREFERENCED_PARAMETER(init);
	UNREFERENCED_PARAMETER(attrs);
	memset(&g_DeviceObj, 0, sizeof(g_DeviceObj));
	memset(&g_DeviceCtx, 0, sizeof(g_DeviceCtx));
	g_DeviceObj.context = &g_DeviceCtx;
	*dev = &g_DeviceObj;
	return STATUS_SUCCESS;
}

PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE dev)
{
	UNREFERENCED_PARAMETER(dev);
	return &g_WdmDevObj;
}

NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE dev, const int *guid, PVOID ref)
{
	UNREFERENCED_PARAMETER(dev);
	UNREFERENCED_PARAMETER(guid);
	UNREFERENCED_PARAMETER(ref);
	return STATUS_SUCCESS;
}

NTSTATUS WdfLookasideListCreate(PWDF_OBJECT_ATTRIBUTES attrs, SIZE_T bufSize, ULONG poolType, PWDF_OBJECT_ATTRIBUTES memAttrs, ULONG poolTag, WDFLOOKASIDE *list)
{
	UNREFERENCED_PARAMETER(attrs);
	UNREFERENCED_PARAMETER(bufSize);
	UNREFERENCED_PARAMETER(poolType);
	UNREFERENCED_PARAMETER(memAttrs);
	UNREFERENCED_PARAMETER(poolTag);
	*list = &g_DummyLookaside;
	return STATUS_SUCCESS;
}

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock)
{
	UNREFERENCED_PARAMETER(attrs);
	*lock = AllocMockLock();
	return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock)
{
	if (lock && lock->mutexInitialized) {
		pthread_mutex_lock(&lock->mutex);
	}
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
	if (lock && lock->mutexInitialized) {
		pthread_mutex_unlock(&lock->mutex);
	}

	if (lock != NULL && lock == g_DeviceCtx.InputStateLock) {
		pthread_mutex_lock(&g_PauseMutex);
		if (g_PauseOnInputStateUnlock) {
			g_PauseOnInputStateUnlock = FALSE;
			g_FramePaused = TRUE;
			pthread_cond_broadcast(&g_PauseCond);
			while (!g_AllowFrameResume) {
				pthread_cond_wait(&g_PauseCond, &g_PauseMutex);
			}
		}
		pthread_mutex_unlock(&g_PauseMutex);
	}
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
	UNREFERENCED_PARAMETER(attrs);
	*lock = AllocMockLock();
	return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
{
	UNREFERENCED_PARAMETER(timeout);
	if (lock && lock->mutexInitialized) {
		pthread_mutex_lock(&lock->mutex);
	}
	return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
	if (lock && lock->mutexInitialized) {
		pthread_mutex_unlock(&lock->mutex);
	}
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
	UNREFERENCED_PARAMETER(cfg);
	UNREFERENCED_PARAMETER(attrs);
	*timer = &g_DummyTimer;
	return STATUS_SUCCESS;
}

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
	UNREFERENCED_PARAMETER(timer);
	UNREFERENCED_PARAMETER(dueTime);
	pthread_mutex_lock(&g_MockStateMutex);
	g_TimerStartCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
	return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
	UNREFERENCED_PARAMETER(timer);
	UNREFERENCED_PARAMETER(wait);
	pthread_mutex_lock(&g_MockStateMutex);
	g_TimerStopCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
	return TRUE;
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi)
{
	UNREFERENCED_PARAMETER(cfg);
	UNREFERENCED_PARAMETER(attrs);
	*wi = &g_DummyWorkItem;
	return STATUS_SUCCESS;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM wi)
{
	UNREFERENCED_PARAMETER(wi);
	pthread_mutex_lock(&g_MockStateMutex);
	g_WorkItemEnqueueCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
}
VOID WdfWorkItemFlush(WDFWORKITEM wi) { UNREFERENCED_PARAMETER(wi); }

VOID ExInitializeRundownProtection(PEX_RUNDOWN_REF r) { if (r) memset(r, 0, sizeof(*r)); }
VOID ExReInitializeRundownProtection(PEX_RUNDOWN_REF r) { if (r) memset(r, 0, sizeof(*r)); }
BOOLEAN ExAcquireRundownProtection(PEX_RUNDOWN_REF r) { UNREFERENCED_PARAMETER(r); return TRUE; }
VOID ExReleaseRundownProtection(PEX_RUNDOWN_REF r) { UNREFERENCED_PARAMETER(r); }
VOID ExWaitForRundownProtectionRelease(PEX_RUNDOWN_REF r) { UNREFERENCED_PARAMETER(r); }

NTSTATUS WdfIoQueueCreate(WDFDEVICE dev, PWDF_IO_QUEUE_CONFIG cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFQUEUE *q)
{
	UNREFERENCED_PARAMETER(dev);
	UNREFERENCED_PARAMETER(cfg);
	UNREFERENCED_PARAMETER(attrs);
	*q = &g_DummyQueue;
	return STATUS_SUCCESS;
}

VOID WdfIoQueueGetState(WDFQUEUE q, ULONG *queueReqs, ULONG *driverReqs)
{
	UNREFERENCED_PARAMETER(q);
	if (queueReqs) *queueReqs = 0;
	if (driverReqs) *driverReqs = 0;
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST *req)
{
	UNREFERENCED_PARAMETER(q);
	pthread_mutex_lock(&g_MockStateMutex);
	if (g_NextHidReadRequest == NULL) {
		pthread_mutex_unlock(&g_MockStateMutex);
		return STATUS_NO_MORE_ENTRIES;
	}
	*req = g_NextHidReadRequest;
	g_NextHidReadRequest = NULL;
	pthread_mutex_unlock(&g_MockStateMutex);
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
	UNREFERENCED_PARAMETER(attrs);
	UNREFERENCED_PARAMETER(target);
	UNREFERENCED_PARAMETER(req);
	return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
	UNREFERENCED_PARAMETER(req);
	UNREFERENCED_PARAMETER(params);
	return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreate(PWDF_OBJECT_ATTRIBUTES attrs, ULONG poolType, ULONG poolTag, SIZE_T size, WDFMEMORY *mem, PVOID *buf)
{
	UNREFERENCED_PARAMETER(attrs);
	UNREFERENCED_PARAMETER(poolType);
	UNREFERENCED_PARAMETER(poolTag);
	UNREFERENCED_PARAMETER(size);
	UNREFERENCED_PARAMETER(mem);
	UNREFERENCED_PARAMETER(buf);
	return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfMemoryCreatePreallocated(PWDF_OBJECT_ATTRIBUTES attrs, PVOID buf, SIZE_T size, WDFMEMORY *mem)
{
	UNREFERENCED_PARAMETER(attrs);
	UNREFERENCED_PARAMETER(buf);
	UNREFERENCED_PARAMETER(size);
	UNREFERENCED_PARAMETER(mem);
	return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE l, WDFMEMORY *mem)
{
	UNREFERENCED_PARAMETER(l);
	UNREFERENCED_PARAMETER(mem);
	return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfIoTargetFormatRequestForInternalIoctl(WDFIOTARGET t, WDFREQUEST r, ULONG ioctl, WDFMEMORY inBuf, PVOID inOff, WDFMEMORY outBuf, PVOID outOff)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(r);
	UNREFERENCED_PARAMETER(ioctl);
	UNREFERENCED_PARAMETER(inBuf);
	UNREFERENCED_PARAMETER(inOff);
	UNREFERENCED_PARAMETER(outBuf);
	UNREFERENCED_PARAMETER(outOff);
	return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(WDFREQUEST r, PFN_WDF_REQUEST_COMPLETION_ROUTINE cb, WDFCONTEXT ctx)
{
	UNREFERENCED_PARAMETER(r);
	UNREFERENCED_PARAMETER(cb);
	UNREFERENCED_PARAMETER(ctx);
}

BOOLEAN WdfRequestSend(WDFREQUEST r, WDFIOTARGET t, PWDF_REQUEST_SEND_OPTIONS opts)
{
	UNREFERENCED_PARAMETER(r);
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(opts);
	return FALSE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req) { return req ? req->status : STATUS_UNSUCCESSFUL; }
SIZE_T WdfRequestGetInformation(WDFREQUEST req) { return req ? req->info : 0; }
VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info) { if (req) req->info = info; }

VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
	if (req) {
		req->status = status;
		req->completed = TRUE;
	}
	pthread_mutex_lock(&g_MockStateMutex);
	g_CompletedCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
}

VOID WdfRequestCompleteWithInformation(WDFREQUEST req, NTSTATUS status, SIZE_T info)
{
	if (req) {
		req->info = info;
		req->status = status;
		req->completed = TRUE;
	}
	pthread_mutex_lock(&g_MockStateMutex);
	g_CompletedCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
}

NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST r, WDFQUEUE q)
{
	UNREFERENCED_PARAMETER(q);
	pthread_mutex_lock(&g_MockStateMutex);
	g_NextHidReadRequest = r;
	pthread_mutex_unlock(&g_MockStateMutex);
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRequeue(WDFREQUEST r)
{
	if (r) r->requeued = TRUE;
	pthread_mutex_lock(&g_MockStateMutex);
	g_RequeuedCount++;
	pthread_mutex_unlock(&g_MockStateMutex);
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
	if (!req) return STATUS_INVALID_PARAMETER;
	*mem = req;
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveInputBuffer(WDFREQUEST req, SIZE_T minLen, PVOID *buf, SIZE_T *len)
{
	if (!req || req->bufferSize < minLen) return STATUS_BUFFER_TOO_SMALL;
	*buf = req->buffer;
	if (len) *len = req->bufferSize;
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputBuffer(WDFREQUEST req, SIZE_T minLen, PVOID *buf, SIZE_T *len)
{
	if (!req || req->bufferSize < minLen) return STATUS_BUFFER_TOO_SMALL;
	*buf = req->buffer;
	if (len) *len = req->bufferSize;
	return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
	if (!mem || !mem->buffer || offset + numBytes > mem->bufferSize) {
		return STATUS_BUFFER_TOO_SMALL;
	}
	memcpy((UCHAR *)mem->buffer + offset, buf, numBytes);
	return STATUS_SUCCESS;
}

PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size)
{
	if (!mem) return NULL;
	if (size) *size = mem->bufferSize;
	return mem->buffer;
}

VOID WdfObjectDelete(WDFOBJECT obj) { UNREFERENCED_PARAMETER(obj); }
VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action)
{
	UNREFERENCED_PARAMETER(dev);
	UNREFERENCED_PARAMETER(action);
}

NTSTATUS WdfIoTargetSendInternalIoctlSynchronously(WDFIOTARGET t, WDFREQUEST r, ULONG ioctl, PWDF_MEMORY_DESCRIPTOR inDesc, PWDF_MEMORY_DESCRIPTOR outDesc, PWDF_REQUEST_SEND_OPTIONS opts, PULONG_PTR bytes)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(r);
	UNREFERENCED_PARAMETER(ioctl);
	UNREFERENCED_PARAMETER(inDesc);
	UNREFERENCED_PARAMETER(outDesc);
	UNREFERENCED_PARAMETER(opts);
	if (bytes) *bytes = 0;
	return STATUS_SUCCESS;
}

PIRP WdfRequestWdmGetIrp(WDFREQUEST req) { return req ? &req->irp : NULL; }

VOID WdfRequestGetParameters(WDFREQUEST req, PWDF_REQUEST_PARAMETERS params)
{
	if (req && params) {
		*params = req->params;
	}
}

VOID WdfRequestFormatRequestUsingCurrentType(WDFREQUEST req) { UNREFERENCED_PARAMETER(req); }

LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *freq)
{
	LARGE_INTEGER v = { 0 };
	if (freq) freq->QuadPart = 1000;
	return v;
}

ULONGLONG KeQueryInterruptTime(VOID) { return g_MockNowMs * 10000ULL; }

NTSTATUS WdfIoTargetCreate(WDFDEVICE d, PWDF_OBJECT_ATTRIBUTES a, WDFIOTARGET *t)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(a);
	*t = NULL;
	return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetOpen(WDFIOTARGET t, PWDF_IO_TARGET_OPEN_PARAMS p)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(p);
	return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetStart(WDFIOTARGET t) { UNREFERENCED_PARAMETER(t); return STATUS_SUCCESS; }
VOID WdfIoTargetPurge(WDFIOTARGET t, WDF_IO_TARGET_PURGE_IO_ACTION a)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(a);
}
PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET t) { UNREFERENCED_PARAMETER(t); return NULL; }
VOID WdfObjectReference(WDFOBJECT o) { UNREFERENCED_PARAMETER(o); }
VOID WdfObjectDereference(WDFOBJECT o) { UNREFERENCED_PARAMETER(o); }

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER d, PCUNICODE_STRING s)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(s);
	return NULL;
}
NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT i, PCUNICODE_STRING n)
{
	UNREFERENCED_PARAMETER(i);
	UNREFERENCED_PARAMETER(n);
	return STATUS_SUCCESS;
}
VOID WdfDeviceInitFree(PWDFDEVICE_INIT i) { UNREFERENCED_PARAMETER(i); }
VOID WdfDeviceInitSetFileObjectConfig(PWDFDEVICE_INIT i, PWDF_FILEOBJECT_CONFIG c, PWDF_OBJECT_ATTRIBUTES a)
{
	UNREFERENCED_PARAMETER(i);
	UNREFERENCED_PARAMETER(c);
	UNREFERENCED_PARAMETER(a);
}
NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE d, PCUNICODE_STRING n)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(n);
	return STATUS_SUCCESS;
}
VOID WdfControlFinishInitializing(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT d) { UNREFERENCED_PARAMETER(d); return NULL; }
VOID IoQueueWorkItem(PIO_WORKITEM w, PIO_WORKITEM_ROUTINE r, WORK_QUEUE_TYPE t, PVOID c)
{
	UNREFERENCED_PARAMETER(w);
	UNREFERENCED_PARAMETER(r);
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(c);
}
VOID IoFreeWorkItem(PIO_WORKITEM w) { UNREFERENCED_PARAMETER(w); }
PDEVICE_OBJECT WdfDeviceWdmGetPhysicalDevice(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return NULL; }
VOID ObReferenceObject(PVOID o) { UNREFERENCED_PARAMETER(o); }
VOID ObDereferenceObject(PVOID o) { UNREFERENCED_PARAMETER(o); }
NTSTATUS IoSetDevicePropertyData(PDEVICE_OBJECT p, const VOID *k, ULONG l, ULONG f, ULONG t, ULONG s, PVOID d)
{
	UNREFERENCED_PARAMETER(p);
	UNREFERENCED_PARAMETER(k);
	UNREFERENCED_PARAMETER(l);
	UNREFERENCED_PARAMETER(f);
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(s);
	UNREFERENCED_PARAMETER(d);
	return STATUS_SUCCESS;
}

// Stubs for driver functions outside Device.c / Hid.c / Input.c
NTSTATUS PtpFilterIoQueueInitialize(_In_ WDFDEVICE Device)
{
	PDEVICE_CONTEXT ctx = PtpFilterGetContext(Device);
	ctx->HidReadQueue = &g_DummyQueue;
	return STATUS_SUCCESS;
}

NTSTATUS PtpFilterCreateControlDevice(_In_ WDFDRIVER Driver)
{
	UNREFERENCED_PARAMETER(Driver);
	return STATUS_SUCCESS;
}

VOID PtpFilterDeleteControlDevice(_In_ WDFOBJECT DriverObject)
{
	UNREFERENCED_PARAMETER(DriverObject);
}

VOID PtpFilterHapticTrackpadAdded(_In_ WDFDRIVER Driver) { UNREFERENCED_PARAMETER(Driver); }
VOID PtpFilterHapticTrackpadRemoved(_In_ WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
VOID PtpFilterHapticTrackpadStarted(_In_ WDFDEVICE Device)
{
	UNREFERENCED_PARAMETER(Device);
}
VOID PtpFilterHapticTrackpadStopped(_In_ WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
VOID PtpFilterBatteryTrackpadStarted(_In_ WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
VOID PtpFilterBatteryTrackpadStopped(_In_ WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
VOID PtpBatteryInitialize(WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
VOID PtpBatteryStart(WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
NTSTATUS PtpBatterySuspend(WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); return STATUS_SUCCESS; }
VOID PtpBatteryCleanup(WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); }
NTSTATUS PtpFilterDetourWindowsHIDStack(_In_ WDFDEVICE Device) { UNREFERENCED_PARAMETER(Device); return STATUS_SUCCESS; }
VOID PtpFilterReadSettings(_Inout_ PDRIVER_CONTEXT DriverContext) { UNREFERENCED_PARAMETER(DriverContext); }

// ============================================================================
// Test helpers
// ============================================================================

static TRACKPAD_FINGER_TYPE5 MakeFinger(INT x13, INT y13, UCHAR id, UCHAR state, UCHAR pressure)
{
	TRACKPAD_FINGER_TYPE5 f;
	memset(&f, 0, sizeof(f));
	f.AbsoluteX = (UINT32)(x13 & 0x1FFF);
	f.AbsoluteY = (UINT32)(y13 & 0x1FFF);
	f.TouchMajor = 30;
	f.TouchMinor = 15;
	f.Size = 20;
	f.Pressure = pressure;
	f.Id = id & 0xF;
	f.Orientation = 4;
	f.Finger = 2;
	f.State = state & 0x7;
	return f;
}

static VOID SetupBluetoothDevice(VOID)
{
	struct _MOCK_OBJECT dummyInit;
	memset(&dummyInit, 0, sizeof(dummyInit));

	memset(&g_DriverObj, 0, sizeof(g_DriverObj));
	memset(&g_DriverCtx, 0, sizeof(g_DriverCtx));
	g_SpinLockCount = 0;
	memset(&g_HapticLockObj, 0, sizeof(g_HapticLockObj));
	pthread_mutex_init(&g_HapticLockObj.mutex, NULL);
	g_HapticLockObj.mutexInitialized = TRUE;
	memset(&g_SettingsLockObj, 0, sizeof(g_SettingsLockObj));
	pthread_mutex_init(&g_SettingsLockObj.mutex, NULL);
	g_SettingsLockObj.mutexInitialized = TRUE;

	pthread_mutex_lock(&g_MockStateMutex);
	g_NextHidReadRequest = NULL;
	g_RequeuedCount = 0;
	g_MockNowMs = 100ULL;
	g_TimerStartCount = 0;
	g_TimerStopCount = 0;
	g_WorkItemEnqueueCount = 0;
	pthread_mutex_unlock(&g_MockStateMutex);

	pthread_mutex_lock(&g_PauseMutex);
	g_PauseOnInputStateUnlock = FALSE;
	g_FramePaused = FALSE;
	g_AllowFrameResume = FALSE;
	pthread_mutex_unlock(&g_PauseMutex);

	g_DriverObj.context = &g_DriverCtx;
	g_DriverCtx.HapticLock = &g_HapticLockObj;
	g_DriverCtx.SettingsLock = &g_SettingsLockObj;
	g_DriverCtx.StopPressure = 0xffffffffu;
	g_DriverCtx.StopSize = 0xffffffffu;
	g_DriverCtx.IgnoreNearFingers = TRUE;

	NTSTATUS status = PtpFilterCreateDevice(&dummyInit, &g_DriverObj);
	CHECK(NT_SUCCESS(status), "PtpFilterCreateDevice failed: 0x%x", (unsigned)status);

	// Configure MT2 bounds and active Bluetooth power epoch (odd = active)
	g_DeviceCtx.VendorID = HID_VID_APPLE_BT;
	g_DeviceCtx.ProductID = HID_PID_MAGIC_TRACKPAD_2;
	g_DeviceCtx.X.min = -3678;
	g_DeviceCtx.X.max = 3934;
	g_DeviceCtx.Y.min = -2479;
	g_DeviceCtx.Y.max = 2586;
	g_DeviceCtx.PowerEpoch = 1;
	g_DeviceCtx.DeviceConfigured = FALSE; // prevent replenish loop during completion
}

static NTSTATUS SendFuncSwitch(UCHAR buttonReport, UCHAR surfaceReport, ULONG reportBufLen)
{
	PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT sel;
	memset(&sel, 0, sizeof(sel));
	sel.ReportID = REPORTID_FUNCSWITCH;
	sel.ButtonReport = buttonReport ? 1 : 0;
	sel.SurfaceReport = surfaceReport ? 1 : 0;

	HID_XFER_PACKET pkt;
	memset(&pkt, 0, sizeof(pkt));
	pkt.reportId = REPORTID_FUNCSWITCH;
	pkt.reportBuffer = (PUCHAR)&sel;
	pkt.reportBufferLen = reportBufLen;

	struct _MOCK_OBJECT req;
	memset(&req, 0, sizeof(req));
	req.irp.UserBuffer = &pkt;
	req.params.Parameters.DeviceIoControl.InputBufferLength = sizeof(HID_XFER_PACKET);

	return PtpFilterSetHidFeatures(&g_DeviceObj, &req);
}

static BOOLEAN FeedBtMt2Frame(
	UINT32 timestamp18,
	UCHAR button,
	const TRACKPAD_FINGER_TYPE5 *fingers,
	size_t fingerCount,
	PTP_REPORT *outReport
)
{
	UCHAR rawBuf[sizeof(TRACKPAD_REPORT_TYPE5) + 8 * sizeof(TRACKPAD_FINGER_TYPE5)];
	size_t rawLen = sizeof(TRACKPAD_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
	memset(rawBuf, 0, rawLen);

	TRACKPAD_REPORT_TYPE5 *mt = (TRACKPAD_REPORT_TYPE5 *)rawBuf;
	mt->ReportId = 0x31;
	mt->Button = button & 1;
	mt->TimestampLow = timestamp18 & 0x1F;
	mt->TimestampHigh = (timestamp18 >> 5) & 0x1FFF;
	if (fingerCount > 0) {
		memcpy(rawBuf + sizeof(TRACKPAD_REPORT_TYPE5), fingers, fingerCount * sizeof(TRACKPAD_FINGER_TYPE5));
	}

	struct _MOCK_OBJECT outReq;
	memset(&outReq, 0, sizeof(outReq));
	memset(outReport, 0xCC, sizeof(*outReport));
	outReq.buffer = outReport;
	outReq.bufferSize = sizeof(*outReport);
	pthread_mutex_lock(&g_MockStateMutex);
	g_NextHidReadRequest = &outReq;
	pthread_mutex_unlock(&g_MockStateMutex);

	struct _MOCK_OBJECT inMem;
	memset(&inMem, 0, sizeof(inMem));
	inMem.buffer = rawBuf;
	inMem.bufferSize = rawLen;

	struct _MOCK_OBJECT inReq;
	memset(&inReq, 0, sizeof(inReq));
	inReq.info = rawLen;
	inReq.status = STATUS_SUCCESS;

	HID_READ_REQUEST_SLOT slot;
	memset(&slot, 0, sizeof(slot));
	slot.OwnerMask = HID_READ_SLOT_COMPLETION_OWNED;

	WORKER_REQUEST_CONTEXT workCtx;
	memset(&workCtx, 0, sizeof(workCtx));
	workCtx.DeviceContext = &g_DeviceCtx;
	workCtx.RequestMemory = &inMem;
	workCtx.PoolSlot = &slot;
	workCtx.PowerEpoch = InterlockedCompareExchange(&g_DeviceCtx.PowerEpoch, 0, 0);
	workCtx.TransportFailureGeneration = InterlockedCompareExchange(&g_DeviceCtx.TransportFailureGeneration, 0, 0);

	WDF_REQUEST_COMPLETION_PARAMS params;
	memset(&params, 0, sizeof(params));
	params.IoStatus.Status = STATUS_SUCCESS;
	params.Parameters.Ioctl.Output.Buffer = &inMem;

	InterlockedIncrement(&g_DeviceCtx.OutstandingTransportReads);
	PtpFilterInputRequestCompletionCallback(&inReq, NULL, &params, &workCtx);

	return outReq.completed && NT_SUCCESS(outReq.status) && outReq.info == sizeof(PTP_REPORT);
}

static VOID TriggerTransportFailureRecovery(LONG expectedEpoch, LONG expectedGeneration)
{
	struct _MOCK_OBJECT inMem;
	memset(&inMem, 0, sizeof(inMem));

	struct _MOCK_OBJECT inReq;
	memset(&inReq, 0, sizeof(inReq));
	inReq.info = 0;
	inReq.status = STATUS_UNSUCCESSFUL;

	HID_READ_REQUEST_SLOT slot;
	memset(&slot, 0, sizeof(slot));
	slot.OwnerMask = HID_READ_SLOT_COMPLETION_OWNED;

	WORKER_REQUEST_CONTEXT workCtx;
	memset(&workCtx, 0, sizeof(workCtx));
	workCtx.DeviceContext = &g_DeviceCtx;
	workCtx.RequestMemory = &inMem;
	workCtx.PoolSlot = &slot;
	workCtx.PowerEpoch = expectedEpoch;
	workCtx.TransportFailureGeneration = expectedGeneration;

	WDF_REQUEST_COMPLETION_PARAMS params;
	memset(&params, 0, sizeof(params));
	params.IoStatus.Status = STATUS_UNSUCCESSFUL;
	params.Parameters.Ioctl.Output.Buffer = &inMem;

	// Drives the production PtpFilterInputRequestCompletionCallback ->
	// PtpFilterScheduleTransportRecovery(ctx, expectedEpoch, expectedGeneration) path.
	InterlockedIncrement(&g_DeviceCtx.OutstandingTransportReads);
	PtpFilterInputRequestCompletionCallback(&inReq, NULL, &params, &workCtx);
}

static VOID PublishSettings(BOOLEAN invertMovement, ULONG stopPressure, BOOLEAN buttonDisabled)
{
	PTP_SETTINGS_SNAPSHOT snap;
	memset(&snap, 0, sizeof(snap));
	snap.ButtonDisabled = buttonDisabled;
	snap.StopPressure = stopPressure;
	snap.StopSize = 0xffffffffu;
	snap.IgnoreNearFingers = TRUE;
	snap.InvertMovement = invertMovement;
	snap.FeedbackClick = PTP_DEFAULT_FEEDBACK_CLICK;
	snap.FeedbackRelease = PTP_DEFAULT_FEEDBACK_RELEASE;
	snap.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;

	LONG seq = PtpFilterBeginSettingsRead(&g_DriverCtx);
	CHECK(PtpFilterPublishSettingsSnapshot(&g_DriverCtx, seq, &snap), "PublishSettingsSnapshot");
}

// ============================================================================
// Tests
// ============================================================================

static VOID TestFuncSwitchSelectiveReporting(VOID)
{
	SetupBluetoothDevice();

	// Defaults on device creation must both be TRUE
	CHECK_EQ_U32(g_DeviceCtx.IsButtonReportOn, TRUE, "Default IsButtonReportOn == TRUE");
	CHECK_EQ_U32(g_DeviceCtx.IsSurfaceReportOn, TRUE, "Default IsSurfaceReportOn == TRUE");

	// Short buffer rejected cleanly without mutating flags
	NTSTATUS shortStatus = SendFuncSwitch(0, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT) - 1);
	CHECK_EQ_U32(shortStatus, STATUS_INVALID_BUFFER_SIZE, "Short FUNCSWITCH buffer rejected");
	CHECK_EQ_U32(g_DeviceCtx.IsButtonReportOn, TRUE, "Short buffer keeps IsButtonReportOn");
	CHECK_EQ_U32(g_DeviceCtx.IsSurfaceReportOn, TRUE, "Short buffer keeps IsSurfaceReportOn");

	TRACKPAD_FINGER_TYPE5 f[1] = { MakeFinger(0, 0, 1, 4, 80) }; // (3678, 2479)
	PTP_REPORT rep;

	// 1. Surface=TRUE, Button=TRUE -> both reported
	CHECK(FeedBtMt2Frame(0x10, 1, f, 1, &rep), "Surface=1 Button=1 frame completed");
	CHECK_EQ_U32(rep.ContactCount, 1, "Surface=1 ContactCount");
	CHECK_EQ_U32(rep.Contacts[0].X, 3678, "Surface=1 X");
	CHECK_EQ_U32(rep.IsButtonClicked, 1, "Button=1 IsButtonClicked");

	// 2. Surface=FALSE, Button=TRUE -> button still reported with ContactCount=0
	CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Set Button=1 Surface=0");
	CHECK_EQ_U32(g_DeviceCtx.IsButtonReportOn, TRUE, "Stored IsButtonReportOn=TRUE");
	CHECK_EQ_U32(g_DeviceCtx.IsSurfaceReportOn, FALSE, "Stored IsSurfaceReportOn=FALSE");
	CHECK(FeedBtMt2Frame(0x20, 1, f, 1, &rep), "Surface=0 Button=1 frame completed");
	CHECK_EQ_U32(rep.ContactCount, 0, "Surface=0 ContactCount == 0");
	CHECK_EQ_U32(rep.IsButtonClicked, 1, "Surface=0 Button=1 still reports button click");
	CHECK_EQ_U32(rep.ScanTime, (USHORT)(0x20 * 10), "Surface=0 ScanTime preserved");

	// 3. Surface=TRUE, Button=FALSE -> contacts reported, button suppressed
	CHECK(NT_SUCCESS(SendFuncSwitch(0, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Set Button=0 Surface=1");
	CHECK(FeedBtMt2Frame(0x30, 1, f, 1, &rep), "Surface=1 Button=0 frame completed");
	CHECK_EQ_U32(rep.ContactCount, 1, "Surface=1 ContactCount");
	CHECK_EQ_U32(rep.Contacts[0].X, 3678, "Surface=1 X");
	CHECK_EQ_U32(rep.IsButtonClicked, 0, "Button=0 suppresses button click");

	// 4. Surface=FALSE, Button=FALSE -> neither reported
	CHECK(NT_SUCCESS(SendFuncSwitch(0, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Set Button=0 Surface=0");
	CHECK(FeedBtMt2Frame(0x40, 1, f, 1, &rep), "Surface=0 Button=0 frame completed");
	CHECK_EQ_U32(rep.ContactCount, 0, "Surface=0 Button=0 ContactCount == 0");
	CHECK_EQ_U32(rep.IsButtonClicked, 0, "Surface=0 Button=0 IsButtonClicked == 0");
}

static VOID TestSettingsReloadResetsPointerLock(VOID)
{
	SetupBluetoothDevice();
	PublishSettings(FALSE, 30, FALSE);

	PTP_REPORT rep;

	// Frame 1: Establish finger id=1 at (1000, 1000) with InvertMovement=FALSE
	TRACKPAD_FINGER_TYPE5 f1[1] = { MakeFinger(-2678, 1479, 1, 4, 80) }; // (1000, 1000)
	CHECK(FeedBtMt2Frame(0x100, 1, f1, 1, &rep), "Reload frame1");
	CHECK_EQ_U32(rep.Contacts[0].X, 1000, "Initial X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 1000, "Initial Y");
	CHECK_EQ_U32(g_DeviceCtx.PrevIsButtonClicked, 1, "PrevIsButtonClicked recorded");

	// Frame 2: Pressure drops below StopPressure -> locks id=1 at (1000, 1000)
	TRACKPAD_FINGER_TYPE5 f2[1] = { MakeFinger(-2000, 1000, 1, 4, 10) };
	CHECK(FeedBtMt2Frame(0x110, 1, f2, 1, &rep), "Reload frame2 lock");
	CHECK_EQ_U32(rep.Contacts[0].X, 1000, "Locked X before reload");
	CHECK_EQ_U32(rep.Contacts[0].Y, 1000, "Locked Y before reload");
	CHECK_EQ_U32(g_DeviceCtx.PrevPtpReportAux1.Id, 1u | (1u << 31), "PrevAux1 locked before reload");

	// Live settings reload: flip InvertMovement = TRUE (advances SettingsPublishedSequence)
	PublishSettings(TRUE, 30, FALSE);

	// Frame 3: Next BT frame must reset PrevAux1/PrevAux2/PrevIsButtonClicked and report fresh
	// inverted coordinates for raw (-2678, 1479) -> normal (1000, 1000) -> inverted (6612, 4065),
	// NOT stale locked (1000, 1000)!
	TRACKPAD_FINGER_TYPE5 f3[1] = { MakeFinger(-2678, 1479, 1, 4, 10) };
	CHECK(FeedBtMt2Frame(0x120, 0, f3, 1, &rep), "Reload frame3 after InvertMovement flip");
	CHECK_EQ_U32(rep.Contacts[0].X, 7612 - 1000, "Post-reload X uses fresh inverted coordinate (not stale 1000)");
	CHECK_EQ_U32(rep.Contacts[0].Y, 5065 - 1000, "Post-reload Y uses fresh inverted coordinate (not stale 1000)");
	CHECK_EQ_U32(g_DeviceCtx.PrevPtpReportAux1.Id, (UINT32)-1, "PrevAux1 reset on settings reload");
	CHECK_EQ_U32(g_DeviceCtx.PrevPtpReportAux2.Id, (UINT32)-1, "PrevAux2 reset on settings reload");
	CHECK_EQ_U32(g_DeviceCtx.InputSettingsGeneration, g_DriverCtx.SettingsPublishedSequence, "InputSettingsGeneration synced");
}

static VOID TestHidFeaturePacketValidation(VOID)
{
	SetupBluetoothDevice();

	// 1. PtpFilterGetHidFeatures: NULL reportBuffer -> STATUS_INVALID_PARAMETER, info == 0
	{
		HID_XFER_PACKET pkt;
		memset(&pkt, 0, sizeof(pkt));
		pkt.reportId = REPORTID_DEVICE_CAPS;
		pkt.reportBuffer = NULL;
		pkt.reportBufferLen = sizeof(PTP_DEVICE_CAPS_FEATURE_REPORT);

		struct _MOCK_OBJECT req;
		memset(&req, 0, sizeof(req));
		req.irp.UserBuffer = &pkt;
		req.params.Parameters.DeviceIoControl.OutputBufferLength = sizeof(HID_XFER_PACKET);

		NTSTATUS status = PtpFilterGetHidFeatures(&g_DeviceObj, &req);
		CHECK_EQ_U32(status, STATUS_INVALID_PARAMETER, "GetHidFeatures NULL reportBuffer");
		CHECK_EQ_U32(req.info, 0, "GetHidFeatures NULL reportBuffer info == 0");
	}

	// 2. PtpFilterSetHidFeatures: NULL reportBuffer -> STATUS_INVALID_PARAMETER, info == 0
	{
		HID_XFER_PACKET pkt;
		memset(&pkt, 0, sizeof(pkt));
		pkt.reportId = REPORTID_FUNCSWITCH;
		pkt.reportBuffer = NULL;
		pkt.reportBufferLen = sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT);

		struct _MOCK_OBJECT req;
		memset(&req, 0, sizeof(req));
		req.irp.UserBuffer = &pkt;
		req.params.Parameters.DeviceIoControl.InputBufferLength = sizeof(HID_XFER_PACKET);

		NTSTATUS status = PtpFilterSetHidFeatures(&g_DeviceObj, &req);
		CHECK_EQ_U32(status, STATUS_INVALID_PARAMETER, "SetHidFeatures NULL reportBuffer");
		CHECK_EQ_U32(req.info, 0, "SetHidFeatures NULL reportBuffer info == 0");
		CHECK_EQ_U32(g_DeviceCtx.IsButtonReportOn, TRUE, "NULL reportBuffer keeps IsButtonReportOn");
		CHECK_EQ_U32(g_DeviceCtx.IsSurfaceReportOn, TRUE, "NULL reportBuffer keeps IsSurfaceReportOn");
	}

	// 3. PtpFilterSetHidFeatures: short REPORTID_REPORTMODE -> STATUS_INVALID_BUFFER_SIZE, info == 0
	{
		PTP_DEVICE_INPUT_MODE_REPORT modeRep;
		memset(&modeRep, 0, sizeof(modeRep));
		modeRep.ReportID = REPORTID_REPORTMODE;
		modeRep.Mode = PTP_COLLECTION_WINDOWS;

		HID_XFER_PACKET pkt;
		memset(&pkt, 0, sizeof(pkt));
		pkt.reportId = REPORTID_REPORTMODE;
		pkt.reportBuffer = (PUCHAR)&modeRep;
		pkt.reportBufferLen = sizeof(PTP_DEVICE_INPUT_MODE_REPORT) - 1;

		struct _MOCK_OBJECT req;
		memset(&req, 0, sizeof(req));
		req.irp.UserBuffer = &pkt;
		req.params.Parameters.DeviceIoControl.InputBufferLength = sizeof(HID_XFER_PACKET);

		NTSTATUS status = PtpFilterSetHidFeatures(&g_DeviceObj, &req);
		CHECK_EQ_U32(status, STATUS_INVALID_BUFFER_SIZE, "SetHidFeatures short REPORTMODE");
		CHECK_EQ_U32(req.info, 0, "SetHidFeatures short REPORTMODE info == 0");
	}
}

static VOID StartActiveBtThreeFingerDrag(VOID)
{
	PTP_REPORT rep;

	// Enable three-finger drag
	g_DriverCtx.ThreeFingerDrag = TRUE;
	g_DriverCtx.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;

	// Frame 1: 3 fingers land -> TFD_STATE_ARMED
	g_MockNowMs = 100ULL;
	TRACKPAD_FINGER_TYPE5 f1[3] = {
		MakeFinger(-2678, 1479, 1, 4, 80), // (1000, 1000)
		MakeFinger(-2478, 1479, 2, 4, 80), // (1200, 1000)
		MakeFinger(-2278, 1479, 3, 4, 80), // (1400, 1000)
	};
	CHECK(FeedBtMt2Frame(0x100, 0, f1, 3, &rep), "TFD frame1 armed");
	CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_ARMED, "TFD entered ARMED");

	// Frame 2: 3 fingers move > deadzone (100 units) -> TFD_STATE_DRAGGING with synthetic button-down
	g_MockNowMs = 110ULL;
	TRACKPAD_FINGER_TYPE5 f2[3] = {
		MakeFinger(-2578, 1479, 1, 4, 80), // (1100, 1000)
		MakeFinger(-2378, 1479, 2, 4, 80), // (1300, 1000)
		MakeFinger(-2178, 1479, 3, 4, 80), // (1500, 1000)
	};
	CHECK(FeedBtMt2Frame(0x110, 0, f2, 3, &rep), "TFD frame2 dragging");
	CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "TFD entered DRAGGING");
	CHECK_EQ_U32(rep.IsButtonClicked, 1, "TFD active drag sets synthetic IsButtonClicked == 1");
	CHECK_EQ_U32(rep.ContactCount, 1, "TFD active drag synthesizes 1-finger contact");
}

static VOID TestSurfaceOffResetsActiveThreeFingerDrag(VOID)
{
	// Subtest A: HidReadQueue has a queued read request when surface turns off ->
	// release is delivered immediately, and after surface turns back on a 1-finger
	// frame passes through cleanly with IsButtonClicked == 0.
	{
		SetupBluetoothDevice();
		StartActiveBtThreeFingerDrag();

		PTP_REPORT releaseRep;
		struct _MOCK_OBJECT releaseReq;
		memset(&releaseReq, 0, sizeof(releaseReq));
		memset(&releaseRep, 0xCC, sizeof(releaseRep));
		releaseReq.buffer = &releaseRep;
		releaseReq.bufferSize = sizeof(releaseRep);
		g_NextHidReadRequest = &releaseReq;

		int stopsBefore = g_TimerStopCount;
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest A: Surface OFF");
		CHECK(g_TimerStopCount > stopsBefore, "Subtest A: WdfTimerStop called on surface off");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Subtest A: TFD reset to IDLE");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_FALSE, "Subtest A: pending release immediately delivered");
		CHECK(releaseReq.completed && NT_SUCCESS(releaseReq.status) && releaseReq.info == sizeof(PTP_REPORT), "Subtest A: queued read completed with button-up");
		CHECK_EQ_U32(releaseRep.IsButtonClicked, 0, "Subtest A: delivered release has IsButtonClicked == 0");
		CHECK_EQ_U32(releaseRep.ContactCount, 0, "Subtest A: delivered release has ContactCount == 0");

		// Re-enable surface and send a 1-finger frame
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest A: Surface ON");
		g_MockNowMs = 500ULL;
		TRACKPAD_FINGER_TYPE5 oneFinger[1] = { MakeFinger(-1278, 879, 9, 4, 80) }; // (2400, 1600)
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x500, 0, oneFinger, 1, &rep), "Subtest A: 1-finger frame after surface ON");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Subtest A: TFD stays IDLE");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Subtest A: 1-finger frame has IsButtonClicked == 0 (no stale drag)");
		CHECK_EQ_U32(rep.ContactCount, 1, "Subtest A: 1-finger frame ContactCount == 1");
		CHECK_EQ_U32(rep.Contacts[0].X, 2400, "Subtest A: 1-finger frame X passthrough");
		CHECK_EQ_U32(rep.Contacts[0].Y, 1600, "Subtest A: 1-finger frame Y passthrough");
	}

	// Subtest B: HidReadQueue is empty when surface turns off -> release is queued,
	// flushed by the next upstream HID read (PtpFilterInputProcessRequest), and a
	// subsequent 1-finger frame after surface-on passes through cleanly.
	{
		SetupBluetoothDevice();
		StartActiveBtThreeFingerDrag();
		g_NextHidReadRequest = NULL;

		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest B: Surface OFF with empty queue");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Subtest B: TFD reset to IDLE");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_TRUE, "Subtest B: release queued while queue empty");

		// Next upstream HID read flushes the queued synthetic button-up
		PTP_REPORT releaseRep;
		struct _MOCK_OBJECT releaseReq;
		memset(&releaseReq, 0, sizeof(releaseReq));
		memset(&releaseRep, 0xCC, sizeof(releaseRep));
		releaseReq.buffer = &releaseRep;
		releaseReq.bufferSize = sizeof(releaseRep);
		PtpFilterInputProcessRequest(&g_DeviceObj, &releaseReq);

		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_FALSE, "Subtest B: pending release flushed on next HID read");
		CHECK(releaseReq.completed && NT_SUCCESS(releaseReq.status) && releaseReq.info == sizeof(PTP_REPORT), "Subtest B: next HID read completed with button-up");
		CHECK_EQ_U32(releaseRep.IsButtonClicked, 0, "Subtest B: flushed release IsButtonClicked == 0");
		CHECK_EQ_U32(releaseRep.ContactCount, 0, "Subtest B: flushed release ContactCount == 0");

		// Re-enable surface and send a 1-finger frame
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest B: Surface ON");
		g_MockNowMs = 500ULL;
		TRACKPAD_FINGER_TYPE5 oneFinger[1] = { MakeFinger(-1278, 879, 9, 4, 80) }; // (2400, 1600)
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x500, 0, oneFinger, 1, &rep), "Subtest B: 1-finger frame after surface ON");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Subtest B: TFD stays IDLE");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Subtest B: 1-finger frame IsButtonClicked == 0");
		CHECK_EQ_U32(rep.ContactCount, 1, "Subtest B: 1-finger frame ContactCount == 1");
		CHECK_EQ_U32(rep.Contacts[0].X, 2400, "Subtest B: 1-finger frame X passthrough");
		CHECK_EQ_U32(rep.Contacts[0].Y, 1600, "Subtest B: 1-finger frame Y passthrough");
	}

	// Subtest C: HidReadQueue is empty at surface-off, surface turns back ON before
	// any read arrives, then a 1-finger hardware frame arrives -> PtpFilterInputParseMT2Report
	// delivers the queued synthetic button-up first, and the next 1-finger frame passes through.
	{
		SetupBluetoothDevice();
		StartActiveBtThreeFingerDrag();
		g_NextHidReadRequest = NULL;

		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest C: Surface OFF");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Subtest C: TFD reset to IDLE");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_TRUE, "Subtest C: release queued");

		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Subtest C: Surface ON");

		g_MockNowMs = 500ULL;
		TRACKPAD_FINGER_TYPE5 oneFinger[1] = { MakeFinger(-1278, 879, 9, 4, 80) }; // (2400, 1600)
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x500, 0, oneFinger, 1, &rep), "Subtest C: first frame delivers queued release");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_FALSE, "Subtest C: pending release cleared");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Subtest C: queued release IsButtonClicked == 0");
		CHECK_EQ_U32(rep.ContactCount, 0, "Subtest C: queued release ContactCount == 0");

		g_MockNowMs = 510ULL;
		CHECK(FeedBtMt2Frame(0x510, 0, oneFinger, 1, &rep), "Subtest C: subsequent 1-finger frame passes through");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Subtest C: 1-finger frame IsButtonClicked == 0");
		CHECK_EQ_U32(rep.ContactCount, 1, "Subtest C: 1-finger frame ContactCount == 1");
		CHECK_EQ_U32(rep.Contacts[0].X, 2400, "Subtest C: 1-finger frame X passthrough");
		CHECK_EQ_U32(rep.Contacts[0].Y, 1600, "Subtest C: 1-finger frame Y passthrough");
	}
}

typedef struct _PAUSED_FRAME_ARGS {
	UINT32 Timestamp18;
	UCHAR Button;
	TRACKPAD_FINGER_TYPE5 Fingers[3];
	size_t FingerCount;
	PTP_REPORT OutReport;
	BOOLEAN Completed;
} PAUSED_FRAME_ARGS;

static void *PausedFrameThreadMain(void *arg)
{
	PAUSED_FRAME_ARGS *args = (PAUSED_FRAME_ARGS *)arg;
	args->Completed = FeedBtMt2Frame(
		args->Timestamp18,
		args->Button,
		args->Fingers,
		args->FingerCount,
		&args->OutReport
	);
	return NULL;
}

static VOID ArmInputStateReleasePause(VOID)
{
	pthread_mutex_lock(&g_PauseMutex);
	g_PauseOnInputStateUnlock = TRUE;
	g_FramePaused = FALSE;
	g_AllowFrameResume = FALSE;
	pthread_mutex_unlock(&g_PauseMutex);
}

static VOID WaitForFramePause(VOID)
{
	pthread_mutex_lock(&g_PauseMutex);
	while (!g_FramePaused) {
		pthread_cond_wait(&g_PauseCond, &g_PauseMutex);
	}
	pthread_mutex_unlock(&g_PauseMutex);
}

static VOID ResumePausedFrame(VOID)
{
	pthread_mutex_lock(&g_PauseMutex);
	g_AllowFrameResume = TRUE;
	pthread_cond_broadcast(&g_PauseCond);
	pthread_mutex_unlock(&g_PauseMutex);
}

static VOID TestPausedFrameSurfaceOffRace(VOID)
{
	// Subtest 1: Pause the first 3-finger frame immediately after
	// PtpFilterInputParseMT2Report samples IsSurfaceReportOn and releases
	// InputStateLock. Complete SendFuncSwitch(1, 0, ...) and verify IDLE.
	// Resume the paused pre-switch frame and verify it does NOT re-arm TFD
	// (Surface=0, Phase=IDLE, Contacts=0). Then re-enable surface and verify
	// the first frame after re-enable works cleanly.
	{
		SetupBluetoothDevice();
		g_DriverCtx.ThreeFingerDrag = TRUE;
		g_DriverCtx.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 0;
		args.FingerCount = 3;
		args.Fingers[0] = MakeFinger(-2678, 1479, 1, 4, 80); // (1000, 1000)
		args.Fingers[1] = MakeFinger(-2478, 1479, 2, 4, 80); // (1200, 1000)
		args.Fingers[2] = MakeFinger(-2278, 1479, 3, 4, 80); // (1400, 1000)

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused race 1: pthread_create");

		WaitForFramePause();

		// Complete surface-off switch while the pre-switch frame is paused
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused race 1: SendFuncSwitch(1, 0)");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsSurfaceReportOn, 0, 0), FALSE, "Paused race 1: Surface=0 before resume");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused race 1: IDLE after SendFuncSwitch(1, 0)");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused race 1: pthread_join");

		CHECK(args.Completed, "Paused race 1: pre-switch frame completed");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsSurfaceReportOn, 0, 0), FALSE, "Paused race 1: Surface remains 0 after resume");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused race 1: pre-switch frame did NOT re-arm TFD");
		CHECK_EQ_U32(args.OutReport.ContactCount, 0, "Paused race 1: pre-switch frame contacts suppressed");
		CHECK_EQ_U32(args.OutReport.IsButtonClicked, 0, "Paused race 1: pre-switch frame button == 0");

		// Re-enable surface and verify the first frame after re-enable
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused race 1: SendFuncSwitch(1, 1)");
		g_MockNowMs = 200ULL;
		TRACKPAD_FINGER_TYPE5 oneFinger[1] = { MakeFinger(-1278, 879, 9, 4, 80) }; // (2400, 1600)
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x200, 0, oneFinger, 1, &rep), "Paused race 1: first frame after re-enable");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused race 1: TFD stays IDLE on 1-finger frame");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Paused race 1: first post-re-enable frame IsButtonClicked == 0");
		CHECK_EQ_U32(rep.ContactCount, 1, "Paused race 1: first post-re-enable frame ContactCount == 1");
		CHECK_EQ_U32(rep.Contacts[0].X, 2400, "Paused race 1: first post-re-enable frame X");
		CHECK_EQ_U32(rep.Contacts[0].Y, 1600, "Paused race 1: first post-re-enable frame Y");
	}

	// Subtest 2: Surface turns OFF and then back ON while the pre-switch
	// 3-finger frame is paused. SurfaceReportGeneration must still block the
	// pre-switch frame from re-arming TFD, and the first 3-finger gesture after
	// re-enable must arm and drag cleanly.
	{
		SetupBluetoothDevice();
		g_DriverCtx.ThreeFingerDrag = TRUE;
		g_DriverCtx.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 0;
		args.FingerCount = 3;
		args.Fingers[0] = MakeFinger(-2678, 1479, 1, 4, 80); // (1000, 1000)
		args.Fingers[1] = MakeFinger(-2478, 1479, 2, 4, 80); // (1200, 1000)
		args.Fingers[2] = MakeFinger(-2278, 1479, 3, 4, 80); // (1400, 1000)

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused race 2: pthread_create");

		WaitForFramePause();

		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused race 2: SendFuncSwitch(1, 0)");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused race 2: IDLE after surface off");
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused race 2: SendFuncSwitch(1, 1)");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsSurfaceReportOn, 0, 0), TRUE, "Paused race 2: Surface=1 before resume");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused race 2: pthread_join");

		CHECK(args.Completed, "Paused race 2: pre-switch frame completed");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused race 2: pre-switch frame did NOT re-arm after OFF->ON");
		CHECK_EQ_U32(args.OutReport.ContactCount, 0, "Paused race 2: pre-switch frame contacts suppressed after OFF->ON");

		// First frame after re-enable (3-finger down -> ARMED, then move -> DRAGGING)
		g_MockNowMs = 200ULL;
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x200, 0, args.Fingers, 3, &rep), "Paused race 2: first 3-finger frame after re-enable");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_ARMED, "Paused race 2: first post-re-enable 3-finger frame arms TFD");

		g_MockNowMs = 210ULL;
		TRACKPAD_FINGER_TYPE5 moved[3] = {
			MakeFinger(-2578, 1479, 1, 4, 80), // (1100, 1000)
			MakeFinger(-2378, 1479, 2, 4, 80), // (1300, 1000)
			MakeFinger(-2178, 1479, 3, 4, 80), // (1500, 1000)
		};
		CHECK(FeedBtMt2Frame(0x210, 0, moved, 3, &rep), "Paused race 2: post-re-enable 3-finger drag move");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "Paused race 2: entered DRAGGING cleanly");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "Paused race 2: synthetic drag button-down");
		CHECK_EQ_U32(rep.ContactCount, 1, "Paused race 2: synthetic drag 1-finger contact");
	}

	// Subtest 3: Button-only mode (Button=1, Surface=0) with DeviceConfigured=TRUE.
	// Pause a Button=1 frame at the InputStateLock release hook, trigger production
	// PtpFilterScheduleTransportRecovery(ctx, 1, 0), confirm generation advanced,
	// then resume. The stale button-only frame must NOT complete (must requeue) so
	// an obsolete physical button-down is never delivered after a transport failure,
	// while a fresh physical click in button-only mode still completes cleanly.
	{
		SetupBluetoothDevice();
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused button-only: SendFuncSwitch(1, 0)");
		InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 1;
		args.FingerCount = 0;

		pthread_mutex_lock(&g_MockStateMutex);
		int requeuedBefore = g_RequeuedCount;
		pthread_mutex_unlock(&g_MockStateMutex);

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused button-only: pthread_create");

		WaitForFramePause();

		// Trigger production transport recovery while the button-only frame is paused
		TriggerTransportFailureRecovery(1, 0);
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.DeviceConfigured, 0, 0), FALSE, "Paused button-only: DeviceConfigured cleared by recovery");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.TransportFailureGeneration, 0, 0), 1, "Paused button-only: TransportFailureGeneration advanced to 1");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused button-only: pthread_join");

		pthread_mutex_lock(&g_MockStateMutex);
		int requeuedAfter = g_RequeuedCount;
		pthread_mutex_unlock(&g_MockStateMutex);

		CHECK(!args.Completed, "Paused button-only: stale Button=1 frame must NOT complete");
		CHECK_EQ_U32(requeuedAfter, requeuedBefore + 1, "Paused button-only: stale Button=1 frame requeued upstream read");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.DeviceConfigured, 0, 0), FALSE, "Paused button-only: DeviceConfigured remains FALSE");

		// Fresh physical click/release on the new transport generation still completes cleanly
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x200, 1, NULL, 0, &rep), "Paused button-only: fresh physical button-down completes");
		CHECK_EQ_U32(rep.ContactCount, 0, "Paused button-only: fresh click ContactCount == 0");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "Paused button-only: fresh click IsButtonClicked == 1");

		CHECK(FeedBtMt2Frame(0x210, 0, NULL, 0, &rep), "Paused button-only: fresh physical button-up completes");
		CHECK_EQ_U32(rep.ContactCount, 0, "Paused button-only: fresh release ContactCount == 0");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Paused button-only: fresh release IsButtonClicked == 0");
	}

	// Subtest 4: Paused SendFuncSwitch(0, 0) from BOTH initial modes:
	//   - initialSurface == 0 (Button=1, Surface=0; button-only mode)
	//   - initialSurface == 1 (Button=1, Surface=1; full reporting mode)
	// In both modes, pausing a Button=1 frame at InputStateLock release and
	// completing SendFuncSwitch(0, 0) must suppress physical button-down
	// (IsButtonClicked == 0, ContactCount == 0). Re-enabling must allow fresh
	// physical clicks and releases to complete cleanly.
	for (UCHAR initialSurface = 0; initialSurface <= 1; initialSurface++) {
		SetupBluetoothDevice();
		CHECK(NT_SUCCESS(SendFuncSwitch(1, initialSurface, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused switch(0,0): set initial mode");
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 1;
		if (initialSurface) {
			args.FingerCount = 1;
			args.Fingers[0] = MakeFinger(-1278, 879, 5, 4, 80); // (2400, 1600)
		} else {
			args.FingerCount = 0;
		}

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused switch(0,0): pthread_create");

		WaitForFramePause();

		CHECK(NT_SUCCESS(SendFuncSwitch(0, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused switch(0,0): SendFuncSwitch(0, 0)");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsButtonReportOn, 0, 0), FALSE, "Paused switch(0,0): Button=0 before resume");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsSurfaceReportOn, 0, 0), FALSE, "Paused switch(0,0): Surface=0 before resume");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused switch(0,0): pthread_join");

		CHECK(args.Completed, "Paused switch(0,0): paused frame completed");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsButtonReportOn, 0, 0), FALSE, "Paused switch(0,0): Button stays 0 after resume");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.IsSurfaceReportOn, 0, 0), FALSE, "Paused switch(0,0): Surface stays 0 after resume");
		CHECK_EQ_U32(args.OutReport.ContactCount, 0, "Paused switch(0,0): ContactCount == 0");
		CHECK_EQ_U32(args.OutReport.IsButtonClicked, 0, "Paused switch(0,0): physical down suppressed (IsButtonClicked == 0)");

		// Re-enable initial mode and verify fresh physical click & release
		CHECK(NT_SUCCESS(SendFuncSwitch(1, initialSurface, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused switch(0,0): re-enable initial mode");
		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x200, 1, initialSurface ? args.Fingers : NULL, args.FingerCount, &rep), "Paused switch(0,0): fresh physical click after re-enable");
		CHECK_EQ_U32(rep.ContactCount, initialSurface ? 1 : 0, "Paused switch(0,0): fresh click ContactCount matches mode");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "Paused switch(0,0): fresh click IsButtonClicked == 1");

		CHECK(FeedBtMt2Frame(0x210, 0, initialSurface ? args.Fingers : NULL, args.FingerCount, &rep), "Paused switch(0,0): fresh physical release after re-enable");
		CHECK_EQ_U32(rep.ContactCount, initialSurface ? 1 : 0, "Paused switch(0,0): fresh release ContactCount matches mode");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Paused switch(0,0): fresh release IsButtonClicked == 0");
	}

	// Subtest 5: ButtonReportGeneration suppresses pre-switch physical down
	// across OFF -> ON while paused (both initial modes), and disabling button
	// only (SendFuncSwitch(0, 1)) suppresses physical down while preserving contacts.
	for (UCHAR initialSurface = 0; initialSurface <= 1; initialSurface++) {
		SetupBluetoothDevice();
		CHECK(NT_SUCCESS(SendFuncSwitch(1, initialSurface, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused OFF->ON: set initial mode");
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 1;
		if (initialSurface) {
			args.FingerCount = 1;
			args.Fingers[0] = MakeFinger(-1278, 879, 5, 4, 80); // (2400, 1600)
		} else {
			args.FingerCount = 0;
		}

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused OFF->ON: pthread_create");

		WaitForFramePause();

		CHECK(NT_SUCCESS(SendFuncSwitch(0, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused OFF->ON: SendFuncSwitch(0, 0)");
		CHECK(NT_SUCCESS(SendFuncSwitch(1, initialSurface, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused OFF->ON: SendFuncSwitch(1, initialSurface)");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused OFF->ON: pthread_join");

		CHECK(args.Completed, "Paused OFF->ON: pre-switch frame completed");
		CHECK_EQ_U32(args.OutReport.ContactCount, 0, "Paused OFF->ON: pre-switch ContactCount == 0");
		CHECK_EQ_U32(args.OutReport.IsButtonClicked, 0, "Paused OFF->ON: pre-switch physical down suppressed");

		PTP_REPORT rep;
		CHECK(FeedBtMt2Frame(0x200, 1, initialSurface ? args.Fingers : NULL, args.FingerCount, &rep), "Paused OFF->ON: fresh click after re-enable");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "Paused OFF->ON: fresh click IsButtonClicked == 1");
		CHECK_EQ_U32(rep.ContactCount, initialSurface ? 1 : 0, "Paused OFF->ON: fresh click ContactCount matches mode");
	}
	{
		SetupBluetoothDevice();
		g_MockNowMs = 100ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x100;
		args.Button = 1;
		args.FingerCount = 1;
		args.Fingers[0] = MakeFinger(-1278, 879, 5, 4, 80); // (2400, 1600)

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused button-off only: pthread_create");

		WaitForFramePause();

		CHECK(NT_SUCCESS(SendFuncSwitch(0, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused button-off only: SendFuncSwitch(0, 1)");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused button-off only: pthread_join");

		CHECK(args.Completed, "Paused button-off only: frame completed");
		CHECK_EQ_U32(args.OutReport.ContactCount, 1, "Paused button-off only: contacts preserved when Surface=1");
		CHECK_EQ_U32(args.OutReport.IsButtonClicked, 0, "Paused button-off only: physical down suppressed");
	}

	// Subtest 6: Preserve pending synthetic release during paused SendFuncSwitch(0, 0).
	// Start an active three-finger drag, then pause a Button=1 frame at InputStateLock
	// release (leaving HidReadQueue empty). Complete SendFuncSwitch(0, 0), which resets
	// TFD and queues PendingRelease. Resuming the paused frame must deliver the queued
	// synthetic button-up (IsButtonClicked == 0, ContactCount == 0) instead of dropping
	// it or emitting the stale Button=1, and fresh clicks after re-enable must succeed.
	{
		SetupBluetoothDevice();
		StartActiveBtThreeFingerDrag();
		g_MockNowMs = 120ULL;

		PAUSED_FRAME_ARGS args;
		memset(&args, 0, sizeof(args));
		args.Timestamp18 = 0x120;
		args.Button = 1;
		args.FingerCount = 1;
		args.Fingers[0] = MakeFinger(-1278, 879, 5, 4, 80); // (2400, 1600)

		ArmInputStateReleasePause();
		pthread_t frameThread;
		CHECK(pthread_create(&frameThread, NULL, PausedFrameThreadMain, &args) == 0, "Paused pending release: pthread_create");

		WaitForFramePause();

		// HidReadQueue is empty because the paused frame already dequeued its request.
		CHECK(NT_SUCCESS(SendFuncSwitch(0, 0, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused pending release: SendFuncSwitch(0, 0)");
		CHECK_EQ_U32(g_DeviceCtx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "Paused pending release: TFD reset to IDLE");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_TRUE, "Paused pending release: synthetic release queued");

		ResumePausedFrame();
		CHECK(pthread_join(frameThread, NULL) == 0, "Paused pending release: pthread_join");

		CHECK(args.Completed, "Paused pending release: resumed frame delivered pending release");
		CHECK_EQ_U32(TfdHasPendingRelease(&g_DeviceCtx.ThreeFingerDragState), TFD_FALSE, "Paused pending release: pending release cleared");
		CHECK_EQ_U32(args.OutReport.IsButtonClicked, 0, "Paused pending release: delivered button-up IsButtonClicked == 0");
		CHECK_EQ_U32(args.OutReport.ContactCount, 0, "Paused pending release: delivered button-up ContactCount == 0");

		// Re-enable and verify fresh physical click & release work cleanly
		CHECK(NT_SUCCESS(SendFuncSwitch(1, 1, sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))), "Paused pending release: SendFuncSwitch(1, 1)");
		PTP_REPORT rep;
		g_MockNowMs = 300ULL;
		CHECK(FeedBtMt2Frame(0x300, 1, args.Fingers, 1, &rep), "Paused pending release: fresh click after re-enable");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "Paused pending release: fresh click IsButtonClicked == 1");
		CHECK_EQ_U32(rep.ContactCount, 1, "Paused pending release: fresh click ContactCount == 1");

		g_MockNowMs = 310ULL;
		CHECK(FeedBtMt2Frame(0x310, 0, args.Fingers, 1, &rep), "Paused pending release: fresh release after re-enable");
		CHECK_EQ_U32(rep.IsButtonClicked, 0, "Paused pending release: fresh release IsButtonClicked == 0");
		CHECK_EQ_U32(rep.ContactCount, 1, "Paused pending release: fresh release ContactCount == 1");
	}
}

static BOOLEAN FeedRawReport(
	const UCHAR *rawBuf,
	SIZE_T rawLen,
	PTP_REPORT *outReport
)
{
	UCHAR localBuf[REPORT_BUFFER_SIZE];
	struct _MOCK_OBJECT outReq;
	struct _MOCK_OBJECT inMem;
	struct _MOCK_OBJECT inReq;
	HID_READ_REQUEST_SLOT slot;
	WORKER_REQUEST_CONTEXT workCtx;
	WDF_REQUEST_COMPLETION_PARAMS params;

	if (rawLen > sizeof(localBuf)) {
		return FALSE;
	}
	if (rawLen > 0) {
		memcpy(localBuf, rawBuf, rawLen);
	}

	memset(&outReq, 0, sizeof(outReq));
	if (outReport != NULL) {
		memset(outReport, 0xCC, sizeof(*outReport));
		outReq.buffer = outReport;
		outReq.bufferSize = sizeof(*outReport);
		pthread_mutex_lock(&g_MockStateMutex);
		g_NextHidReadRequest = &outReq;
		pthread_mutex_unlock(&g_MockStateMutex);
	}

	memset(&inMem, 0, sizeof(inMem));
	inMem.buffer = localBuf;
	inMem.bufferSize = rawLen;

	memset(&inReq, 0, sizeof(inReq));
	inReq.info = rawLen;
	inReq.status = STATUS_SUCCESS;

	memset(&slot, 0, sizeof(slot));
	slot.OwnerMask = HID_READ_SLOT_COMPLETION_OWNED;

	memset(&workCtx, 0, sizeof(workCtx));
	workCtx.DeviceContext = &g_DeviceCtx;
	workCtx.RequestMemory = &inMem;
	workCtx.PoolSlot = &slot;
	workCtx.PowerEpoch = InterlockedCompareExchange(&g_DeviceCtx.PowerEpoch, 0, 0);
	workCtx.TransportFailureGeneration = InterlockedCompareExchange(&g_DeviceCtx.TransportFailureGeneration, 0, 0);

	memset(&params, 0, sizeof(params));
	params.IoStatus.Status = STATUS_SUCCESS;
	params.Parameters.Ioctl.Output.Buffer = &inMem;

	InterlockedIncrement(&g_DeviceCtx.OutstandingTransportReads);
	PtpFilterInputRequestCompletionCallback(&inReq, NULL, &params, &workCtx);

	pthread_mutex_lock(&g_MockStateMutex);
	if (g_NextHidReadRequest == &outReq) {
		g_NextHidReadRequest = NULL;
	}
	pthread_mutex_unlock(&g_MockStateMutex);

	return outReq.completed && NT_SUCCESS(outReq.status) && outReq.info == sizeof(PTP_REPORT);
}

static VOID TestMouseReportBoundedParsing(VOID)
{
	// 1. 1024-byte (REPORT_BUFFER_SIZE) all-0x02 buffer must terminate in O(1)
	//    stack space and follow the spurious transport read path instead of
	//    recursing or completing an upstream PTP report.
	{
		SetupBluetoothDevice();
		InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);

		UCHAR allMouseBuf[REPORT_BUFFER_SIZE];
		memset(allMouseBuf, 0x02, sizeof(allMouseBuf));

		PTP_REPORT rep;
		CHECK(!FeedRawReport(allMouseBuf, sizeof(allMouseBuf), &rep),
			"All-0x02 1024B buffer must not complete an upstream PTP report");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 0, 0), 1,
			"All-0x02 1024B buffer increments ConsecutiveEmptyReads via spurious path");
		CHECK_EQ_U32(g_WorkItemEnqueueCount, 1,
			"All-0x02 1024B buffer enqueues recovery work item via spurious path");
		CHECK_EQ_U32(g_TimerStartCount, 0,
			"Single all-0x02 1024B buffer does not immediately arm recovery timer");

		// Repeating until PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD backs off to recovery timer
		for (LONG i = 1; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD; i++) {
			CHECK(!FeedRawReport(allMouseBuf, sizeof(allMouseBuf), &rep),
				"Repeated all-0x02 1024B buffer must not complete upstream report");
		}
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.DeviceConfigured, 0, 0), FALSE,
			"Repeated all-0x02 1024B buffers back off DeviceConfigured to FALSE");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.TransportFailureGeneration, 0, 0), 1,
			"Repeated all-0x02 1024B buffers advance TransportFailureGeneration");
		CHECK_EQ_U32(g_TimerStartCount, 1,
			"Repeated all-0x02 1024B buffers arm recovery timer on backoff");
	}

	// 2. Valid 0x02 + 0x31 combined buffer (8-byte MOUSE_REPORT + valid MT2 report)
	//    must strip the prepended mouse report and complete the upstream PTP report.
	{
		SetupBluetoothDevice();
		InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);
		InterlockedExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 2);

		UCHAR combinedBuf[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5)];
		memset(combinedBuf, 0, sizeof(combinedBuf));

		MOUSE_REPORT *mouse = (MOUSE_REPORT *)combinedBuf;
		mouse->ReportId = 0x02;
		mouse->Button = 0;

		TRACKPAD_REPORT_TYPE5 *mt = (TRACKPAD_REPORT_TYPE5 *)(combinedBuf + sizeof(MOUSE_REPORT));
		mt->ReportId = 0x31;
		mt->Button = 1;
		mt->TimestampLow = 0x10;
		mt->TimestampHigh = 0x08;

		TRACKPAD_FINGER_TYPE5 finger = MakeFinger(-1278, 879, 5, 4, 80); // (2400, 1600)
		memcpy(combinedBuf + sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5), &finger, sizeof(finger));

		PTP_REPORT rep;
		CHECK(FeedRawReport(combinedBuf, sizeof(combinedBuf), &rep),
			"Valid 0x02 + 0x31 combined report must complete upstream PTP report");
		CHECK_EQ_U32(rep.ReportID, REPORTID_MULTITOUCH,
			"Valid 0x02 + 0x31 ReportID == REPORTID_MULTITOUCH");
		CHECK_EQ_U32(rep.ContactCount, 1,
			"Valid 0x02 + 0x31 ContactCount == 1");
		CHECK_EQ_U32(rep.IsButtonClicked, 1,
			"Valid 0x02 + 0x31 IsButtonClicked == 1");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 0, 0), 0,
			"Valid 0x02 + 0x31 resets ConsecutiveEmptyReads to 0");
		CHECK_EQ_U32(g_TimerStartCount, 0,
			"Valid 0x02 + 0x31 does not arm recovery timer");
		CHECK_EQ_U32(g_WorkItemEnqueueCount, 0,
			"Valid 0x02 + 0x31 does not enqueue spurious recovery work item");
	}

	// 3. Pure 8-byte 0x02 mouse report (BufferLength == sizeof(MOUSE_REPORT))
	//    must NOT advance the buffer and must trigger Wellspring recovery.
	{
		SetupBluetoothDevice();
		InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);
		InterlockedExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 3);

		MOUSE_REPORT mouse;
		memset(&mouse, 0, sizeof(mouse));
		mouse.ReportId = 0x02;

		PTP_REPORT rep;
		CHECK(!FeedRawReport((const UCHAR *)&mouse, sizeof(mouse), &rep),
			"Pure 8-byte 0x02 mouse report must not complete upstream PTP report");
		CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 0, 0), 0,
			"Pure 8-byte 0x02 mouse report resets ConsecutiveEmptyReads to 0");
		CHECK_EQ_U32(g_TimerStartCount, 1,
			"Pure 8-byte 0x02 mouse report arms Wellspring recovery timer");
		CHECK_EQ_U32(g_WorkItemEnqueueCount, 0,
			"Pure 8-byte 0x02 mouse report does not enter spurious read path");
	}

	// 4. Truncated 0x02 mouse reports (BufferLength < sizeof(MOUSE_REPORT))
	//    must not underflow BufferLength and must trigger Wellspring recovery.
	{
		const SIZE_T truncatedLens[] = { 1, 4, sizeof(MOUSE_REPORT) - 1 };
		for (size_t i = 0; i < sizeof(truncatedLens) / sizeof(truncatedLens[0]); i++) {
			SetupBluetoothDevice();
			InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);
			InterlockedExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 2);

			UCHAR truncBuf[sizeof(MOUSE_REPORT)];
			memset(truncBuf, 0x02, sizeof(truncBuf));

			PTP_REPORT rep;
			CHECK(!FeedRawReport(truncBuf, truncatedLens[i], &rep),
				"Truncated 0x02 report must not complete upstream PTP report");
			CHECK_EQ_U32(InterlockedCompareExchange(&g_DeviceCtx.ConsecutiveEmptyReads, 0, 0), 0,
				"Truncated 0x02 report resets ConsecutiveEmptyReads to 0");
			CHECK_EQ_U32(g_TimerStartCount, 1,
				"Truncated 0x02 report arms Wellspring recovery timer");
			CHECK_EQ_U32(g_WorkItemEnqueueCount, 0,
				"Truncated 0x02 report does not enter spurious read path");
		}
	}

	// 5. Valid prepended 0x02 followed by a truncated 0x31 payload (< sizeof(TRACKPAD_REPORT_TYPE5))
	//    must be safely intercepted by PtpFilterInputParseMT2Report's length check.
	{
		SetupBluetoothDevice();
		InterlockedExchange(&g_DeviceCtx.DeviceConfigured, TRUE);

		UCHAR shortMtBuf[sizeof(MOUSE_REPORT) + 2];
		memset(shortMtBuf, 0, sizeof(shortMtBuf));
		shortMtBuf[0] = 0x02;
		shortMtBuf[sizeof(MOUSE_REPORT)] = 0x31;

		PTP_REPORT rep;
		CHECK(!FeedRawReport(shortMtBuf, sizeof(shortMtBuf), &rep),
			"0x02 + truncated 0x31 must not complete upstream PTP report");
		CHECK_EQ_U32(g_TimerStartCount, 1,
			"0x02 + truncated 0x31 arms recovery timer via MT2 length check");
		CHECK_EQ_U32(g_WorkItemEnqueueCount, 0,
			"0x02 + truncated 0x31 does not enter spurious read path");
	}
}

int main(void)
{
	TestFuncSwitchSelectiveReporting();
	TestSettingsReloadResetsPointerLock();
	TestHidFeaturePacketValidation();
	TestSurfaceOffResetsActiveThreeFingerDrag();
	TestPausedFrameSurfaceOffRace();
	TestMouseReportBoundedParsing();

	if (g_Failures != 0) {
		fprintf(stderr, "FAILED: %d failure(s) out of %d checks.\n", g_Failures, g_Checks);
		return 1;
	}

	printf("PASSED: %d checks across Bluetooth Hid.c/Input.c selective reporting, TFD reset, and settings reload parity.\n", g_Checks);
	return 0;
}
