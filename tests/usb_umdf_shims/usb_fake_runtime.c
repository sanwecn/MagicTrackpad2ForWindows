// usb_fake_runtime.c: Shared host-side WDF/UMDF/Win32 fake runtime implementation
// for AmtPtpDeviceUsbUm tests.

#include "usb_fake_runtime.h"

#include <assert.h>
#include <stdlib.h>
#include <time.h>

int g_hAmtPtpDeviceTraceProvider = 0;
const GUID GUID_DEVINTERFACE_AmtPtpDevice = 1;

USB_FAKE_RUNTIME g_usb_fake;

/* -------------------------------------------------------------------------
 * Pause gate helpers
 * ------------------------------------------------------------------------- */

VOID UsbFakePauseGateInit(USB_FAKE_PAUSE_GATE *gate)
{
	assert(pthread_mutex_init(&gate->mutex, NULL) == 0);
	assert(pthread_cond_init(&gate->cond, NULL) == 0);
	gate->armed = FALSE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->initialized = TRUE;
}

VOID UsbFakePauseGateDestroy(USB_FAKE_PAUSE_GATE *gate)
{
	if (gate->initialized) {
		pthread_cond_destroy(&gate->cond);
		pthread_mutex_destroy(&gate->mutex);
		gate->initialized = FALSE;
	}
}

VOID UsbFakePauseGateArm(USB_FAKE_PAUSE_GATE *gate, pthread_t targetThread)
{
	pthread_mutex_lock(&gate->mutex);
	gate->armed = TRUE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->targetThread = targetThread;
	pthread_mutex_unlock(&gate->mutex);
}

VOID UsbFakePauseGateDisarm(USB_FAKE_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	gate->armed = FALSE;
	gate->resume = TRUE;
	pthread_cond_broadcast(&gate->cond);
	pthread_mutex_unlock(&gate->mutex);
}

VOID UsbFakePauseGateHitIfArmed(USB_FAKE_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	if (gate->armed && pthread_equal(pthread_self(), gate->targetThread)) {
		gate->armed = FALSE;
		gate->paused = TRUE;
		pthread_cond_broadcast(&gate->cond);
		while (!gate->resume) {
			pthread_cond_wait(&gate->cond, &gate->mutex);
		}
		gate->paused = FALSE;
	}
	pthread_mutex_unlock(&gate->mutex);
}

VOID UsbFakePauseGateWaitUntilPaused(USB_FAKE_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	while (!gate->paused) {
		pthread_cond_wait(&gate->cond, &gate->mutex);
	}
	pthread_mutex_unlock(&gate->mutex);
}

VOID UsbFakePauseGateResume(USB_FAKE_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	gate->resume = TRUE;
	pthread_cond_broadcast(&gate->cond);
	pthread_mutex_unlock(&gate->mutex);
}

/* -------------------------------------------------------------------------
 * Queue helpers
 * ------------------------------------------------------------------------- */

VOID UsbFakeQueueInit(USB_FAKE_QUEUE *q)
{
	memset(q, 0, sizeof(*q));
	assert(pthread_mutex_init(&q->mutex, NULL) == 0);
	q->initialized = TRUE;
}

VOID UsbFakeQueueDestroy(USB_FAKE_QUEUE *q)
{
	if (q->initialized) {
		pthread_mutex_destroy(&q->mutex);
		q->initialized = FALSE;
	}
}

VOID UsbFakeQueuePush(USB_FAKE_QUEUE *q, WDFREQUEST req)
{
	pthread_mutex_lock(&q->mutex);
	assert(q->count < USB_FAKE_QUEUE_CAPACITY);
	q->items[q->tail] = req;
	q->tail = (q->tail + 1) % USB_FAKE_QUEUE_CAPACITY;
	q->count++;
	pthread_mutex_unlock(&q->mutex);
}

size_t UsbFakeQueueCount(USB_FAKE_QUEUE *q)
{
	size_t n;
	pthread_mutex_lock(&q->mutex);
	n = q->count;
	pthread_mutex_unlock(&q->mutex);
	return n;
}

/* -------------------------------------------------------------------------
 * Runtime lifecycle
 * ------------------------------------------------------------------------- */

VOID UsbFakeRuntimeReset(VOID)
{
	if (g_usb_fake.runtimeLockInitialized) {
		pthread_mutex_lock(&g_usb_fake.runtimeLock);
		for (int i = 0; i < g_usb_fake.waitLockCount; i++) {
			if (g_usb_fake.waitLocks[i] != NULL) {
				pthread_mutex_destroy(&g_usb_fake.waitLocks[i]->mutex);
				free(g_usb_fake.waitLocks[i]);
				g_usb_fake.waitLocks[i] = NULL;
			}
		}
		g_usb_fake.waitLockCount = 0;
		pthread_mutex_unlock(&g_usb_fake.runtimeLock);
		pthread_mutex_destroy(&g_usb_fake.runtimeLock);
		g_usb_fake.runtimeLockInitialized = FALSE;
	}

	memset(&g_usb_fake, 0, sizeof(g_usb_fake));
	assert(pthread_mutex_init(&g_usb_fake.runtimeLock, NULL) == 0);
	g_usb_fake.runtimeLockInitialized = TRUE;
	g_usb_fake.usbVendorId = USB_VENDOR_ID_APPLE;
	g_usb_fake.usbProductId = USB_DEVICE_ID_APPLE_MAGICTRACKPAD2;
}

VOID UsbFakeDestroySrwLock(PSRWLOCK lock)
{
	if (lock != NULL && lock->initialized) {
		pthread_rwlock_destroy(&lock->rwlock);
		lock->initialized = 0;
	}
}

/* -------------------------------------------------------------------------
 * SRWLOCK
 * ------------------------------------------------------------------------- */

VOID InitializeSRWLock(PSRWLOCK lock)
{
	assert(pthread_rwlock_init(&lock->rwlock, NULL) == 0);
	lock->initialized = 1;
}

VOID AcquireSRWLockExclusive(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_wrlock(&lock->rwlock) == 0);
}

VOID ReleaseSRWLockExclusive(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_unlock(&lock->rwlock) == 0);
}

VOID AcquireSRWLockShared(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_rdlock(&lock->rwlock) == 0);
}

VOID ReleaseSRWLockShared(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_unlock(&lock->rwlock) == 0);
}

/* -------------------------------------------------------------------------
 * WDF context & device APIs
 * ------------------------------------------------------------------------- */

PVOID UsbFakeGetContext(WDFOBJECT obj)
{
	if (g_usb_fake.hooks.GetContext != NULL) {
		return g_usb_fake.hooks.GetContext(obj);
	}
	if (obj != NULL) {
		return (PVOID)obj;
	}
	return g_usb_fake.defaultDeviceContext;
}

WDFDEVICE WdfObjectContextGetObject(WDFCONTEXT Context)
{
	if (g_usb_fake.hooks.ObjectContextGetObject != NULL) {
		return g_usb_fake.hooks.ObjectContextGetObject(Context);
	}
	return (WDFDEVICE)Context;
}

WDFDRIVER WdfGetDriver(VOID)
{
	return (WDFDRIVER)(intptr_t)1;
}

NTSTATUS WdfDriverOpenParametersRegistryKey(WDFDRIVER Driver, ULONG DesiredAccess, PWDF_OBJECT_ATTRIBUTES KeyAttributes, WDFKEY *Key)
{
	UNREFERENCED_PARAMETER(Driver);
	UNREFERENCED_PARAMETER(DesiredAccess);
	UNREFERENCED_PARAMETER(KeyAttributes);
	*Key = NULL;
	return STATUS_UNSUCCESSFUL;
}

NTSTATUS WdfRegistryQueryULong(WDFKEY Key, PUNICODE_STRING ValueName, PULONG Value)
{
	UNREFERENCED_PARAMETER(Key);
	UNREFERENCED_PARAMETER(ValueName);
	UNREFERENCED_PARAMETER(Value);
	return STATUS_UNSUCCESSFUL;
}

VOID WdfRegistryClose(WDFKEY Key)
{
	UNREFERENCED_PARAMETER(Key);
}

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT DeviceInit, WDF_PNPPOWER_EVENT_CALLBACKS *PnpPowerEventCallbacks)
{
	UNREFERENCED_PARAMETER(DeviceInit);
	UNREFERENCED_PARAMETER(PnpPowerEventCallbacks);
}

NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *DeviceInit, PWDF_OBJECT_ATTRIBUTES DeviceAttributes, WDFDEVICE *Device)
{
	UNREFERENCED_PARAMETER(DeviceInit);
	UNREFERENCED_PARAMETER(DeviceAttributes);
	*Device = (WDFDEVICE)g_usb_fake.defaultDeviceContext;
	return STATUS_SUCCESS;
}

VOID WdfDeviceSetPnpCapabilities(WDFDEVICE Device, WDF_DEVICE_PNP_CAPABILITIES *PnpCapabilities)
{
	UNREFERENCED_PARAMETER(Device);
	UNREFERENCED_PARAMETER(PnpCapabilities);
}

NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE Device, const GUID *InterfaceClassGUID, PCWSTR ReferenceString)
{
	UNREFERENCED_PARAMETER(Device);
	UNREFERENCED_PARAMETER(InterfaceClassGUID);
	UNREFERENCED_PARAMETER(ReferenceString);
	return STATUS_SUCCESS;
}

/* -------------------------------------------------------------------------
 * WDF WaitLock, WorkItem, Timer
 * ------------------------------------------------------------------------- */

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES LockAttributes, WDFWAITLOCK *Lock)
{
	UNREFERENCED_PARAMETER(LockAttributes);
	USB_FAKE_WAITLOCK *wl = (USB_FAKE_WAITLOCK *)calloc(1, sizeof(USB_FAKE_WAITLOCK));
	assert(wl != NULL);
	assert(pthread_mutex_init(&wl->mutex, NULL) == 0);
	pthread_mutex_lock(&g_usb_fake.runtimeLock);
	assert(g_usb_fake.waitLockCount < USB_FAKE_MAX_WAITLOCKS);
	g_usb_fake.waitLocks[g_usb_fake.waitLockCount++] = wl;
	pthread_mutex_unlock(&g_usb_fake.runtimeLock);
	*Lock = (WDFWAITLOCK)wl;
	return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LONGLONG *Timeout)
{
	if (g_usb_fake.hooks.WaitLockAcquire != NULL) {
		return g_usb_fake.hooks.WaitLockAcquire(Lock, Timeout);
	}
	UNREFERENCED_PARAMETER(Timeout);
	if (Lock != NULL) {
		USB_FAKE_WAITLOCK *wl = (USB_FAKE_WAITLOCK *)Lock;
		assert(pthread_mutex_lock(&wl->mutex) == 0);
	}
	return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK Lock)
{
	if (g_usb_fake.hooks.WaitLockRelease != NULL) {
		g_usb_fake.hooks.WaitLockRelease(Lock);
		return;
	}
	if (Lock != NULL) {
		USB_FAKE_WAITLOCK *wl = (USB_FAKE_WAITLOCK *)Lock;
		assert(pthread_mutex_unlock(&wl->mutex) == 0);
	}
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *Config, PWDF_OBJECT_ATTRIBUTES Attributes, WDFWORKITEM *WorkItem)
{
	if (g_usb_fake.hooks.WorkItemCreate != NULL) {
		return g_usb_fake.hooks.WorkItemCreate(Config, Attributes, WorkItem);
	}
	UNREFERENCED_PARAMETER(Config);
	UNREFERENCED_PARAMETER(Attributes);
	*WorkItem = (WDFWORKITEM)(intptr_t)0x1001;
	return STATUS_SUCCESS;
}

WDFOBJECT WdfWorkItemGetParentObject(WDFWORKITEM WorkItem)
{
	if (g_usb_fake.hooks.WorkItemGetParentObject != NULL) {
		return g_usb_fake.hooks.WorkItemGetParentObject(WorkItem);
	}
	UNREFERENCED_PARAMETER(WorkItem);
	return (WDFOBJECT)g_usb_fake.defaultDeviceContext;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM WorkItem)
{
	if (g_usb_fake.hooks.WorkItemEnqueue != NULL) {
		g_usb_fake.hooks.WorkItemEnqueue(WorkItem);
		return;
	}
	UNREFERENCED_PARAMETER(WorkItem);
}

VOID WdfWorkItemFlush(WDFWORKITEM WorkItem)
{
	if (g_usb_fake.hooks.WorkItemFlush != NULL) {
		g_usb_fake.hooks.WorkItemFlush(WorkItem);
		return;
	}
	UNREFERENCED_PARAMETER(WorkItem);
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *Config, PWDF_OBJECT_ATTRIBUTES Attributes, WDFTIMER *Timer)
{
	if (g_usb_fake.hooks.TimerCreate != NULL) {
		return g_usb_fake.hooks.TimerCreate(Config, Attributes, Timer);
	}
	UNREFERENCED_PARAMETER(Config);
	UNREFERENCED_PARAMETER(Attributes);
	*Timer = (WDFTIMER)(intptr_t)0x2001;
	return STATUS_SUCCESS;
}

WDFOBJECT WdfTimerGetParentObject(WDFTIMER Timer)
{
	if (g_usb_fake.hooks.TimerGetParentObject != NULL) {
		return g_usb_fake.hooks.TimerGetParentObject(Timer);
	}
	if (g_usb_fake.defaultDeviceContext != NULL) {
		return (WDFOBJECT)g_usb_fake.defaultDeviceContext;
	}
	return (WDFOBJECT)Timer;
}

BOOLEAN WdfTimerStart(WDFTIMER Timer, LONGLONG DueTime)
{
	if (g_usb_fake.hooks.TimerStart != NULL) {
		return g_usb_fake.hooks.TimerStart(Timer, DueTime);
	}
	UNREFERENCED_PARAMETER(Timer);
	UNREFERENCED_PARAMETER(DueTime);
	return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER Timer, BOOLEAN Wait)
{
	if (g_usb_fake.hooks.TimerStop != NULL) {
		return g_usb_fake.hooks.TimerStop(Timer, Wait);
	}
	UNREFERENCED_PARAMETER(Timer);
	UNREFERENCED_PARAMETER(Wait);
	return TRUE;
}

/* -------------------------------------------------------------------------
 * WDF IoTarget & USB Device/Pipe
 * ------------------------------------------------------------------------- */

WDFIOTARGET WdfUsbTargetPipeGetIoTarget(WDFUSBPIPE Pipe)
{
	return (WDFIOTARGET)Pipe;
}

NTSTATUS WdfIoTargetStart(WDFIOTARGET IoTarget)
{
	if (g_usb_fake.hooks.IoTargetStart != NULL) {
		return g_usb_fake.hooks.IoTargetStart(IoTarget);
	}
	UNREFERENCED_PARAMETER(IoTarget);
	return STATUS_SUCCESS;
}

VOID WdfIoTargetStop(WDFIOTARGET IoTarget, WDF_IO_TARGET_SENT_IO_ACTION Action)
{
	if (g_usb_fake.hooks.IoTargetStop != NULL) {
		g_usb_fake.hooks.IoTargetStop(IoTarget, Action);
		return;
	}
	UNREFERENCED_PARAMETER(IoTarget);
	UNREFERENCED_PARAMETER(Action);
}

NTSTATUS WdfUsbTargetDeviceCreate(WDFDEVICE Device, PWDF_OBJECT_ATTRIBUTES Attributes, WDFUSBDEVICE *UsbDevice)
{
	UNREFERENCED_PARAMETER(Device);
	UNREFERENCED_PARAMETER(Attributes);
	*UsbDevice = (WDFUSBDEVICE)(intptr_t)0x3001;
	return STATUS_SUCCESS;
}

VOID WdfUsbTargetDeviceGetDeviceDescriptor(WDFUSBDEVICE UsbDevice, PUSB_DEVICE_DESCRIPTOR UsbDeviceDescriptor)
{
	UNREFERENCED_PARAMETER(UsbDevice);
	memset(UsbDeviceDescriptor, 0, sizeof(*UsbDeviceDescriptor));
	UsbDeviceDescriptor->idVendor = g_usb_fake.usbVendorId;
	UsbDeviceDescriptor->idProduct = g_usb_fake.usbProductId;
}

NTSTATUS WdfUsbTargetDeviceRetrieveInformation(WDFUSBDEVICE UsbDevice, PWDF_USB_DEVICE_INFORMATION Information)
{
	UNREFERENCED_PARAMETER(UsbDevice);
	Information->Traits = WDF_USB_DEVICE_TRAIT_AT_HIGH_SPEED;
	return STATUS_SUCCESS;
}

WDFUSBINTERFACE WdfUsbTargetDeviceGetInterface(WDFUSBDEVICE UsbDevice, UCHAR InterfaceIndex)
{
	UNREFERENCED_PARAMETER(UsbDevice);
	UNREFERENCED_PARAMETER(InterfaceIndex);
	return (WDFUSBINTERFACE)(intptr_t)0x4001;
}

UCHAR WdfUsbInterfaceGetNumConfiguredPipes(WDFUSBINTERFACE UsbInterface)
{
	UNREFERENCED_PARAMETER(UsbInterface);
	return 1;
}

WDFUSBPIPE WdfUsbInterfaceGetConfiguredPipe(WDFUSBINTERFACE UsbInterface, UCHAR PipeIndex, PWDF_USB_PIPE_INFORMATION PipeInfo)
{
	UNREFERENCED_PARAMETER(UsbInterface);
	UNREFERENCED_PARAMETER(PipeIndex);
	PipeInfo->PipeType = WdfUsbPipeTypeInterrupt;
	return (WDFUSBPIPE)(intptr_t)0x5001;
}

VOID WdfUsbTargetPipeSetNoMaximumPacketSizeCheck(WDFUSBPIPE Pipe)
{
	UNREFERENCED_PARAMETER(Pipe);
}

NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE Pipe, PWDF_USB_CONTINUOUS_READER_CONFIG Config)
{
	UNREFERENCED_PARAMETER(Pipe);
	UNREFERENCED_PARAMETER(Config);
	return STATUS_SUCCESS;
}

NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
	WDFUSBDEVICE UsbDevice,
	WDFREQUEST Request,
	PWDF_REQUEST_SEND_OPTIONS RequestOptions,
	PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
	PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
	PULONG BytesTransferred)
{
	if (g_usb_fake.hooks.UsbControlTransfer != NULL) {
		return g_usb_fake.hooks.UsbControlTransfer(
			UsbDevice, Request, RequestOptions, SetupPacket, MemoryDescriptor, BytesTransferred);
	}
	UNREFERENCED_PARAMETER(UsbDevice);
	UNREFERENCED_PARAMETER(Request);
	UNREFERENCED_PARAMETER(RequestOptions);
	UNREFERENCED_PARAMETER(SetupPacket);
	if (BytesTransferred != NULL && MemoryDescriptor != NULL) {
		*BytesTransferred = MemoryDescriptor->BufferLength;
	}
	return STATUS_SUCCESS;
}

/* -------------------------------------------------------------------------
 * WDF Memory, Queue, Request
 * ------------------------------------------------------------------------- */

NTSTATUS UsbFakeWdfMemoryCreate(PWDF_OBJECT_ATTRIBUTES Attributes, int PoolType, ULONG PoolTag, size_t BufferSize, WDFMEMORY *Memory, PVOID *Buffer)
{
	UNREFERENCED_PARAMETER(Attributes);
	UNREFERENCED_PARAMETER(PoolType);
	UNREFERENCED_PARAMETER(PoolTag);
	USB_FAKE_MEMORY *m = (USB_FAKE_MEMORY *)calloc(1, sizeof(USB_FAKE_MEMORY));
	assert(m != NULL);
	m->buf = calloc(1, BufferSize > 0 ? BufferSize : 1);
	assert(m->buf != NULL);
	m->len = BufferSize;
	m->ownsBuf = TRUE;
	*Memory = (WDFMEMORY)m;
	if (Buffer != NULL) {
		*Buffer = m->buf;
	}
	return STATUS_SUCCESS;
}

VOID WdfObjectDelete(WDFOBJECT Object)
{
	USB_FAKE_MEMORY *m = (USB_FAKE_MEMORY *)Object;
	if (m != NULL) {
		if (m->ownsBuf) {
			free(m->buf);
		}
		free(m);
	}
}

PVOID WdfMemoryGetBuffer(WDFMEMORY Memory, size_t *BufferSize)
{
	if (g_usb_fake.hooks.MemoryGetBuffer != NULL) {
		return g_usb_fake.hooks.MemoryGetBuffer(Memory, BufferSize);
	}
	USB_FAKE_MEMORY *m = (USB_FAKE_MEMORY *)Memory;
	if (BufferSize != NULL) {
		*BufferSize = m->len;
	}
	return m->buf;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY DestinationMemory, size_t DestinationOffset, PVOID Buffer, size_t NumBytesToCopyFrom)
{
	if (g_usb_fake.hooks.MemoryCopyFromBuffer != NULL) {
		return g_usb_fake.hooks.MemoryCopyFromBuffer(DestinationMemory, DestinationOffset, Buffer, NumBytesToCopyFrom);
	}
	USB_FAKE_MEMORY *m = (USB_FAKE_MEMORY *)DestinationMemory;
	if (DestinationOffset + NumBytesToCopyFrom > m->len) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	memcpy((UCHAR *)m->buf + DestinationOffset, Buffer, NumBytesToCopyFrom);
	return STATUS_SUCCESS;
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE Queue, WDFREQUEST *OutRequest)
{
	if (g_usb_fake.hooks.IoQueueRetrieveNextRequest != NULL) {
		return g_usb_fake.hooks.IoQueueRetrieveNextRequest(Queue, OutRequest);
	}
	USB_FAKE_QUEUE *q = (USB_FAKE_QUEUE *)Queue;
	NTSTATUS st = STATUS_NO_MORE_ENTRIES;
	if (q == NULL) {
		return STATUS_NO_MORE_ENTRIES;
	}
	pthread_mutex_lock(&q->mutex);
	if (q->count > 0) {
		*OutRequest = q->items[q->head];
		q->head = (q->head + 1) % USB_FAKE_QUEUE_CAPACITY;
		q->count--;
		st = STATUS_SUCCESS;
	}
	pthread_mutex_unlock(&q->mutex);
	return st;
}

NTSTATUS WdfRequestRetrieveInputMemory(WDFREQUEST Request, WDFMEMORY *Memory)
{
	if (g_usb_fake.hooks.RequestRetrieveInputMemory != NULL) {
		return g_usb_fake.hooks.RequestRetrieveInputMemory(Request, Memory);
	}
	USB_FAKE_REQUEST *r = (USB_FAKE_REQUEST *)Request;
	*Memory = (WDFMEMORY)&r->inMem;
	return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST Request, WDFMEMORY *Memory)
{
	if (g_usb_fake.hooks.RequestRetrieveOutputMemory != NULL) {
		return g_usb_fake.hooks.RequestRetrieveOutputMemory(Request, Memory);
	}
	USB_FAKE_REQUEST *r = (USB_FAKE_REQUEST *)Request;
	*Memory = (WDFMEMORY)&r->outMem;
	return STATUS_SUCCESS;
}

NTSTATUS UsbFakeWdfRequestRetrieveOutputBuffer(WDFREQUEST Request, size_t MinimumRequiredSize, PVOID *Buffer, size_t *Length)
{
	if (g_usb_fake.hooks.RequestRetrieveOutputBuffer != NULL) {
		return g_usb_fake.hooks.RequestRetrieveOutputBuffer(Request, MinimumRequiredSize, Buffer, Length);
	}
	USB_FAKE_REQUEST *r = (USB_FAKE_REQUEST *)Request;
	if (r->outMem.len < MinimumRequiredSize) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	*Buffer = r->outMem.buf;
	if (Length != NULL) {
		*Length = r->outMem.len;
	}
	return STATUS_SUCCESS;
}

VOID WdfRequestSetInformation(WDFREQUEST Request, size_t Information)
{
	if (g_usb_fake.hooks.RequestSetInformation != NULL) {
		g_usb_fake.hooks.RequestSetInformation(Request, Information);
		return;
	}
	USB_FAKE_REQUEST *r = (USB_FAKE_REQUEST *)Request;
	r->info = Information;
}

VOID WdfRequestComplete(WDFREQUEST Request, NTSTATUS Status)
{
	if (g_usb_fake.hooks.RequestComplete != NULL) {
		g_usb_fake.hooks.RequestComplete(Request, Status);
		return;
	}
	USB_FAKE_REQUEST *r = (USB_FAKE_REQUEST *)Request;
	r->status = Status;
	__atomic_add_fetch(&r->completedCount, 1, __ATOMIC_RELEASE);
	if (r->heapAllocated) {
		if (r->outMem.ownsBuf) {
			free(r->outMem.buf);
		}
		free(r);
	}
}

NTSTATUS WdfRequestRequeue(WDFREQUEST Request)
{
	if (g_usb_fake.hooks.RequestRequeue != NULL) {
		return g_usb_fake.hooks.RequestRequeue(Request);
	}
	UNREFERENCED_PARAMETER(Request);
	return STATUS_SUCCESS;
}

/* -------------------------------------------------------------------------
 * Win32 timing & thread/pipe/security APIs
 * ------------------------------------------------------------------------- */

BOOL QueryPerformanceCounter(PLARGE_INTEGER lpPerformanceCount)
{
	if (g_usb_fake.hooks.QueryPerformanceCounter != NULL) {
		return g_usb_fake.hooks.QueryPerformanceCounter(lpPerformanceCount);
	}
	struct timespec ts;
	clock_gettime(CLOCK_MONOTONIC, &ts);
	lpPerformanceCount->QuadPart = (LONGLONG)ts.tv_sec * 10000000LL + (LONGLONG)(ts.tv_nsec / 100);
	return TRUE;
}

BOOL QueryPerformanceFrequency(PLARGE_INTEGER lpFrequency)
{
	if (g_usb_fake.hooks.QueryPerformanceFrequency != NULL) {
		return g_usb_fake.hooks.QueryPerformanceFrequency(lpFrequency);
	}
	lpFrequency->QuadPart = 10000000LL;
	return TRUE;
}

ULONGLONG GetTickCount64(VOID)
{
	if (g_usb_fake.hooks.GetTickCount64 != NULL) {
		return g_usb_fake.hooks.GetTickCount64();
	}
	struct timespec ts;
	clock_gettime(CLOCK_MONOTONIC, &ts);
	return (ULONGLONG)ts.tv_sec * 1000ULL + (ULONGLONG)(ts.tv_nsec / 1000000);
}

VOID Sleep(DWORD dwMilliseconds)
{
	if (g_usb_fake.hooks.Sleep != NULL) {
		g_usb_fake.hooks.Sleep(dwMilliseconds);
		return;
	}
	UNREFERENCED_PARAMETER(dwMilliseconds);
}

DWORD GetLastError(VOID)
{
	if (g_usb_fake.hooks.GetLastError != NULL) {
		return g_usb_fake.hooks.GetLastError();
	}
	return ERROR_SUCCESS;
}

BOOL ConvertStringSecurityDescriptorToSecurityDescriptorW(LPCWSTR sddl, DWORD rev, PVOID *sd, PULONG sdSize)
{
	if (g_usb_fake.hooks.ConvertStringSecurityDescriptorToSecurityDescriptorW != NULL) {
		return g_usb_fake.hooks.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, rev, sd, sdSize);
	}
	UNREFERENCED_PARAMETER(sddl);
	UNREFERENCED_PARAMETER(rev);
	if (sd != NULL) *sd = calloc(1, 16);
	if (sdSize != NULL) *sdSize = 16;
	return TRUE;
}

PVOID LocalFree(PVOID hMem)
{
	if (g_usb_fake.hooks.LocalFree != NULL) {
		return g_usb_fake.hooks.LocalFree(hMem);
	}
	free(hMem);
	return NULL;
}

BOOL AllocateAndInitializeSid(PSID_IDENTIFIER_AUTHORITY auth, BYTE count, DWORD s0, DWORD s1, DWORD s2, DWORD s3, DWORD s4, DWORD s5, DWORD s6, DWORD s7, PSID *sid)
{
	if (g_usb_fake.hooks.AllocateAndInitializeSid != NULL) {
		return g_usb_fake.hooks.AllocateAndInitializeSid(auth, count, s0, s1, s2, s3, s4, s5, s6, s7, sid);
	}
	UNREFERENCED_PARAMETER(auth);
	UNREFERENCED_PARAMETER(count);
	UNREFERENCED_PARAMETER(s0);
	UNREFERENCED_PARAMETER(s1);
	UNREFERENCED_PARAMETER(s2);
	UNREFERENCED_PARAMETER(s3);
	UNREFERENCED_PARAMETER(s4);
	UNREFERENCED_PARAMETER(s5);
	UNREFERENCED_PARAMETER(s6);
	UNREFERENCED_PARAMETER(s7);
	if (sid != NULL) *sid = calloc(1, 16);
	return TRUE;
}

PVOID FreeSid(PSID pSid)
{
	if (g_usb_fake.hooks.FreeSid != NULL) {
		return g_usb_fake.hooks.FreeSid(pSid);
	}
	free(pSid);
	return NULL;
}

BOOL CheckTokenMembership(HANDLE TokenHandle, PSID SidToCheck, BOOL *IsMember)
{
	if (g_usb_fake.hooks.CheckTokenMembership != NULL) {
		return g_usb_fake.hooks.CheckTokenMembership(TokenHandle, SidToCheck, IsMember);
	}
	UNREFERENCED_PARAMETER(TokenHandle);
	UNREFERENCED_PARAMETER(SidToCheck);
	if (IsMember != NULL) *IsMember = TRUE;
	return TRUE;
}

BOOL ImpersonateNamedPipeClient(HANDLE hNamedPipe)
{
	if (g_usb_fake.hooks.ImpersonateNamedPipeClient != NULL) {
		return g_usb_fake.hooks.ImpersonateNamedPipeClient(hNamedPipe);
	}
	UNREFERENCED_PARAMETER(hNamedPipe);
	return TRUE;
}

BOOL RevertToSelf(VOID)
{
	if (g_usb_fake.hooks.RevertToSelf != NULL) {
		return g_usb_fake.hooks.RevertToSelf();
	}
	return TRUE;
}

HANDLE CreateNamedPipeW(LPCWSTR name, DWORD openMode, DWORD pipeMode, DWORD maxInst, DWORD outBuf, DWORD inBuf, DWORD timeout, LPSECURITY_ATTRIBUTES sa)
{
	if (g_usb_fake.hooks.CreateNamedPipeW != NULL) {
		return g_usb_fake.hooks.CreateNamedPipeW(name, openMode, pipeMode, maxInst, outBuf, inBuf, timeout, sa);
	}
	UNREFERENCED_PARAMETER(name);
	UNREFERENCED_PARAMETER(openMode);
	UNREFERENCED_PARAMETER(pipeMode);
	UNREFERENCED_PARAMETER(maxInst);
	UNREFERENCED_PARAMETER(outBuf);
	UNREFERENCED_PARAMETER(inBuf);
	UNREFERENCED_PARAMETER(timeout);
	UNREFERENCED_PARAMETER(sa);
	return INVALID_HANDLE_VALUE;
}

BOOL ConnectNamedPipe(HANDLE hNamedPipe, LPOVERLAPPED lpOverlapped)
{
	if (g_usb_fake.hooks.ConnectNamedPipe != NULL) {
		return g_usb_fake.hooks.ConnectNamedPipe(hNamedPipe, lpOverlapped);
	}
	UNREFERENCED_PARAMETER(hNamedPipe);
	UNREFERENCED_PARAMETER(lpOverlapped);
	return FALSE;
}

BOOL ReadFile(HANDLE hFile, LPVOID lpBuffer, DWORD nNumberOfBytesToRead, DWORD *lpNumberOfBytesRead, LPOVERLAPPED lpOverlapped)
{
	if (g_usb_fake.hooks.ReadFile != NULL) {
		return g_usb_fake.hooks.ReadFile(hFile, lpBuffer, nNumberOfBytesToRead, lpNumberOfBytesRead, lpOverlapped);
	}
	UNREFERENCED_PARAMETER(hFile);
	UNREFERENCED_PARAMETER(lpBuffer);
	UNREFERENCED_PARAMETER(nNumberOfBytesToRead);
	UNREFERENCED_PARAMETER(lpOverlapped);
	if (lpNumberOfBytesRead != NULL) *lpNumberOfBytesRead = 0;
	return FALSE;
}

BOOL WriteFile(HANDLE hFile, LPCVOID lpBuffer, DWORD nNumberOfBytesToWrite, DWORD *lpNumberOfBytesWritten, LPOVERLAPPED lpOverlapped)
{
	if (g_usb_fake.hooks.WriteFile != NULL) {
		return g_usb_fake.hooks.WriteFile(hFile, lpBuffer, nNumberOfBytesToWrite, lpNumberOfBytesWritten, lpOverlapped);
	}
	UNREFERENCED_PARAMETER(hFile);
	UNREFERENCED_PARAMETER(lpBuffer);
	UNREFERENCED_PARAMETER(nNumberOfBytesToWrite);
	UNREFERENCED_PARAMETER(lpOverlapped);
	if (lpNumberOfBytesWritten != NULL) *lpNumberOfBytesWritten = 0;
	return FALSE;
}

BOOL CancelIoEx(HANDLE hFile, LPOVERLAPPED lpOverlapped)
{
	if (g_usb_fake.hooks.CancelIoEx != NULL) {
		return g_usb_fake.hooks.CancelIoEx(hFile, lpOverlapped);
	}
	UNREFERENCED_PARAMETER(hFile);
	UNREFERENCED_PARAMETER(lpOverlapped);
	return TRUE;
}

BOOL GetOverlappedResult(HANDLE hFile, LPOVERLAPPED lpOverlapped, DWORD *lpNumberOfBytesTransferred, BOOL bWait)
{
	if (g_usb_fake.hooks.GetOverlappedResult != NULL) {
		return g_usb_fake.hooks.GetOverlappedResult(hFile, lpOverlapped, lpNumberOfBytesTransferred, bWait);
	}
	UNREFERENCED_PARAMETER(hFile);
	UNREFERENCED_PARAMETER(lpOverlapped);
	UNREFERENCED_PARAMETER(bWait);
	if (lpNumberOfBytesTransferred != NULL) *lpNumberOfBytesTransferred = 0;
	return FALSE;
}

BOOL DisconnectNamedPipe(HANDLE hNamedPipe)
{
	if (g_usb_fake.hooks.DisconnectNamedPipe != NULL) {
		return g_usb_fake.hooks.DisconnectNamedPipe(hNamedPipe);
	}
	UNREFERENCED_PARAMETER(hNamedPipe);
	return TRUE;
}

HANDLE CreateEventW(LPSECURITY_ATTRIBUTES sa, BOOL manualReset, BOOL initialState, LPCWSTR name)
{
	if (g_usb_fake.hooks.CreateEventW != NULL) {
		return g_usb_fake.hooks.CreateEventW(sa, manualReset, initialState, name);
	}
	UNREFERENCED_PARAMETER(sa);
	UNREFERENCED_PARAMETER(manualReset);
	UNREFERENCED_PARAMETER(initialState);
	UNREFERENCED_PARAMETER(name);
	return NULL;
}

BOOL SetEvent(HANDLE hEvent)
{
	if (g_usb_fake.hooks.SetEvent != NULL) {
		return g_usb_fake.hooks.SetEvent(hEvent);
	}
	UNREFERENCED_PARAMETER(hEvent);
	return TRUE;
}

BOOL ResetEvent(HANDLE hEvent)
{
	if (g_usb_fake.hooks.ResetEvent != NULL) {
		return g_usb_fake.hooks.ResetEvent(hEvent);
	}
	UNREFERENCED_PARAMETER(hEvent);
	return TRUE;
}

DWORD WaitForMultipleObjects(DWORD nCount, const HANDLE *lpHandles, BOOL bWaitAll, DWORD dwMilliseconds)
{
	if (g_usb_fake.hooks.WaitForMultipleObjects != NULL) {
		return g_usb_fake.hooks.WaitForMultipleObjects(nCount, lpHandles, bWaitAll, dwMilliseconds);
	}
	UNREFERENCED_PARAMETER(nCount);
	UNREFERENCED_PARAMETER(lpHandles);
	UNREFERENCED_PARAMETER(bWaitAll);
	UNREFERENCED_PARAMETER(dwMilliseconds);
	return WAIT_FAILED;
}

DWORD WaitForSingleObject(HANDLE hHandle, DWORD dwMilliseconds)
{
	if (g_usb_fake.hooks.WaitForSingleObject != NULL) {
		return g_usb_fake.hooks.WaitForSingleObject(hHandle, dwMilliseconds);
	}
	UNREFERENCED_PARAMETER(hHandle);
	UNREFERENCED_PARAMETER(dwMilliseconds);
	return WAIT_OBJECT_0;
}

HANDLE CreateThread(LPSECURITY_ATTRIBUTES sa, size_t stackSize, LPTHREAD_START_ROUTINE fn, LPVOID param, DWORD flags, DWORD *tidOut)
{
	if (g_usb_fake.hooks.CreateThread != NULL) {
		return g_usb_fake.hooks.CreateThread(sa, stackSize, fn, param, flags, tidOut);
	}
	UNREFERENCED_PARAMETER(sa);
	UNREFERENCED_PARAMETER(stackSize);
	UNREFERENCED_PARAMETER(fn);
	UNREFERENCED_PARAMETER(param);
	UNREFERENCED_PARAMETER(flags);
	UNREFERENCED_PARAMETER(tidOut);
	return NULL;
}

BOOL CloseHandle(HANDLE hObject)
{
	if (g_usb_fake.hooks.CloseHandle != NULL) {
		return g_usb_fake.hooks.CloseHandle(hObject);
	}
	UNREFERENCED_PARAMETER(hObject);
	return TRUE;
}

/* -------------------------------------------------------------------------
 * Weak defaults for cross-TU AmtPtpDeviceUsbUm driver functions.
 * Automatically overridden whenever the corresponding production .o is linked.
 * ------------------------------------------------------------------------- */

__attribute__((weak))
NTSTATUS AmtPtpControlPanelPipeStart(PDEVICE_CONTEXT ctx)
{
	if (g_usb_fake.hooks.ControlPanelPipeStart != NULL) {
		return g_usb_fake.hooks.ControlPanelPipeStart(ctx);
	}
	UNREFERENCED_PARAMETER(ctx);
	return STATUS_SUCCESS;
}

__attribute__((weak))
VOID AmtPtpControlPanelPipeStop(PDEVICE_CONTEXT ctx)
{
	if (g_usb_fake.hooks.ControlPanelPipeStop != NULL) {
		g_usb_fake.hooks.ControlPanelPipeStop(ctx);
		return;
	}
	UNREFERENCED_PARAMETER(ctx);
}

__attribute__((weak))
NTSTATUS AmtPtpDeviceQueueInitialize(WDFDEVICE dev)
{
	UNREFERENCED_PARAMETER(dev);
	return STATUS_SUCCESS;
}

__attribute__((weak))
NTSTATUS AmtPtpConfigContReaderForInterruptEndPoint(PDEVICE_CONTEXT ctx)
{
	UNREFERENCED_PARAMETER(ctx);
	return STATUS_SUCCESS;
}

__attribute__((weak))
VOID AmtPtpThreeFingerDragTimerCallback(WDFTIMER timer)
{
	UNREFERENCED_PARAMETER(timer);
}

__attribute__((weak))
VOID AmtPtpResetThreeFingerDrag(PDEVICE_CONTEXT ctx)
{
	if (g_usb_fake.hooks.ResetThreeFingerDrag != NULL) {
		g_usb_fake.hooks.ResetThreeFingerDrag(ctx);
		return;
	}
	UNREFERENCED_PARAMETER(ctx);
}

__attribute__((weak))
NTSTATUS AmtPtpLoadSettings(PDEVICE_CONTEXT ctx, BOOLEAN useDefaultsOnOpenFailure)
{
	if (g_usb_fake.hooks.LoadSettings != NULL) {
		return g_usb_fake.hooks.LoadSettings(ctx, useDefaultsOnOpenFailure);
	}
	UNREFERENCED_PARAMETER(ctx);
	UNREFERENCED_PARAMETER(useDefaultsOnOpenFailure);
	return STATUS_SUCCESS;
}

__attribute__((weak))
VOID AmtPtpGetSettings(PDEVICE_CONTEXT ctx, PPTP_SETTINGS settings)
{
	if (g_usb_fake.hooks.GetSettings != NULL) {
		g_usb_fake.hooks.GetSettings(ctx, settings);
		return;
	}
	if (ctx->SettingsLock.initialized) {
		AcquireSRWLockShared(&ctx->SettingsLock);
		*settings = ctx->Settings;
		ReleaseSRWLockShared(&ctx->SettingsLock);
	} else {
		*settings = ctx->Settings;
	}
}

__attribute__((weak))
NTSTATUS AmtPtpApplyHapticFeedback(PDEVICE_CONTEXT ctx)
{
	if (g_usb_fake.hooks.ApplyHapticFeedback != NULL) {
		return g_usb_fake.hooks.ApplyHapticFeedback(ctx);
	}
	UNREFERENCED_PARAMETER(ctx);
	return STATUS_SUCCESS;
}

__attribute__((weak))
NTSTATUS AmtPtpActuate(PDEVICE_CONTEXT ctx, ULONG feedback)
{
	if (g_usb_fake.hooks.Actuate != NULL) {
		return g_usb_fake.hooks.Actuate(ctx, feedback);
	}
	UNREFERENCED_PARAMETER(ctx);
	UNREFERENCED_PARAMETER(feedback);
	return STATUS_SUCCESS;
}

__attribute__((weak))
ULONG ReadSettingValue(PWCHAR name, ULONG defaultValue)
{
	if (g_usb_fake.hooks.ReadSettingValue != NULL) {
		return g_usb_fake.hooks.ReadSettingValue(name, defaultValue);
	}
	UNREFERENCED_PARAMETER(name);
	return defaultValue;
}
