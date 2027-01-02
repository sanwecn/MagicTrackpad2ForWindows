// usb_fake_runtime.h: Shared host-side fake WDF/UMDF/Win32 runtime state and hook API
// for AmtPtpDeviceUsbUm tests.
#pragma once

#include <driver.h>

typedef struct _USB_FAKE_PAUSE_GATE {
	pthread_mutex_t mutex;
	pthread_cond_t  cond;
	BOOLEAN         armed;
	BOOLEAN         paused;
	BOOLEAN         resume;
	pthread_t       targetThread;
	BOOLEAN         initialized;
} USB_FAKE_PAUSE_GATE;

VOID UsbFakePauseGateInit(USB_FAKE_PAUSE_GATE *gate);
VOID UsbFakePauseGateDestroy(USB_FAKE_PAUSE_GATE *gate);
VOID UsbFakePauseGateArm(USB_FAKE_PAUSE_GATE *gate, pthread_t targetThread);
VOID UsbFakePauseGateDisarm(USB_FAKE_PAUSE_GATE *gate);
VOID UsbFakePauseGateHitIfArmed(USB_FAKE_PAUSE_GATE *gate);
VOID UsbFakePauseGateWaitUntilPaused(USB_FAKE_PAUSE_GATE *gate);
VOID UsbFakePauseGateResume(USB_FAKE_PAUSE_GATE *gate);

typedef struct _USB_FAKE_MEMORY {
	void  *buf;
	size_t len;
	BOOLEAN ownsBuf;
} USB_FAKE_MEMORY;

typedef struct _USB_FAKE_REQUEST {
	USB_FAKE_MEMORY inMem;
	USB_FAKE_MEMORY outMem;
	NTSTATUS        status;
	size_t          info;
	int             completedCount;
	int             requeuedCount;
	int             dequeuedCount;
	int             id;
	BOOLEAN         heapAllocated;
} USB_FAKE_REQUEST;

typedef struct _USB_FAKE_WAITLOCK {
	pthread_mutex_t mutex;
	int             tag;
} USB_FAKE_WAITLOCK;

#define USB_FAKE_MAX_WAITLOCKS 32
#define USB_FAKE_QUEUE_CAPACITY 256

typedef struct _USB_FAKE_QUEUE {
	pthread_mutex_t  mutex;
	WDFREQUEST       items[USB_FAKE_QUEUE_CAPACITY];
	size_t           head;
	size_t           tail;
	size_t           count;
	BOOLEAN          initialized;
} USB_FAKE_QUEUE;

VOID UsbFakeQueueInit(USB_FAKE_QUEUE *q);
VOID UsbFakeQueueDestroy(USB_FAKE_QUEUE *q);
VOID UsbFakeQueuePush(USB_FAKE_QUEUE *q, WDFREQUEST req);
size_t UsbFakeQueueCount(USB_FAKE_QUEUE *q);

typedef struct _USB_FAKE_HOOKS {
	PVOID (*GetContext)(WDFOBJECT obj);
	WDFDEVICE (*ObjectContextGetObject)(WDFCONTEXT ctx);

	NTSTATUS (*WaitLockAcquire)(WDFWAITLOCK lock, LONGLONG *timeout);
	VOID (*WaitLockRelease)(WDFWAITLOCK lock);

	NTSTATUS (*WorkItemCreate)(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi);
	WDFOBJECT (*WorkItemGetParentObject)(WDFWORKITEM wi);
	VOID (*WorkItemEnqueue)(WDFWORKITEM wi);
	VOID (*WorkItemFlush)(WDFWORKITEM wi);

	NTSTATUS (*TimerCreate)(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer);
	WDFOBJECT (*TimerGetParentObject)(WDFTIMER timer);
	BOOLEAN (*TimerStart)(WDFTIMER timer, LONGLONG dueTime);
	BOOLEAN (*TimerStop)(WDFTIMER timer, BOOLEAN wait);

	NTSTATUS (*IoTargetStart)(WDFIOTARGET target);
	VOID (*IoTargetStop)(WDFIOTARGET target, WDF_IO_TARGET_SENT_IO_ACTION action);

	NTSTATUS (*UsbControlTransfer)(
		WDFUSBDEVICE UsbDevice,
		WDFREQUEST Request,
		PWDF_REQUEST_SEND_OPTIONS RequestOptions,
		PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
		PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
		PULONG BytesTransferred);

	NTSTATUS (*IoQueueRetrieveNextRequest)(WDFQUEUE queue, WDFREQUEST *outReq);
	NTSTATUS (*RequestRetrieveInputMemory)(WDFREQUEST req, WDFMEMORY *mem);
	NTSTATUS (*RequestRetrieveOutputMemory)(WDFREQUEST req, WDFMEMORY *mem);
	NTSTATUS (*RequestRetrieveOutputBuffer)(WDFREQUEST req, size_t minLen, PVOID *buf, size_t *len);
	PVOID (*MemoryGetBuffer)(WDFMEMORY mem, size_t *size);
	NTSTATUS (*MemoryCopyFromBuffer)(WDFMEMORY mem, size_t off, PVOID src, size_t len);
	VOID (*RequestSetInformation)(WDFREQUEST req, size_t info);
	VOID (*RequestComplete)(WDFREQUEST req, NTSTATUS status);
	NTSTATUS (*RequestRequeue)(WDFREQUEST req);

	BOOL (*QueryPerformanceCounter)(PLARGE_INTEGER counter);
	BOOL (*QueryPerformanceFrequency)(PLARGE_INTEGER freq);
	ULONGLONG (*GetTickCount64)(VOID);
	VOID (*Sleep)(DWORD ms);
	DWORD (*GetLastError)(VOID);

	/* Cross-TU driver hooks (used by weak defaults when another driver .o is not linked) */
	VOID (*ResetThreeFingerDrag)(PDEVICE_CONTEXT ctx);
	NTSTATUS (*LoadSettings)(PDEVICE_CONTEXT ctx, BOOLEAN useDefaultsOnOpenFailure);
	VOID (*GetSettings)(PDEVICE_CONTEXT ctx, PPTP_SETTINGS settings);
	NTSTATUS (*ApplyHapticFeedback)(PDEVICE_CONTEXT ctx);
	NTSTATUS (*Actuate)(PDEVICE_CONTEXT ctx, ULONG feedback);
	ULONG (*ReadSettingValue)(PWCHAR name, ULONG defaultValue);
	NTSTATUS (*ControlPanelPipeStart)(PDEVICE_CONTEXT ctx);
	VOID (*ControlPanelPipeStop)(PDEVICE_CONTEXT ctx);

	/* Win32 named-pipe, security, event, and thread hooks (for ControlPanel.c tests) */
	BOOL (*ConvertStringSecurityDescriptorToSecurityDescriptorW)(LPCWSTR sddl, DWORD rev, PVOID *sd, PULONG sdSize);
	PVOID (*LocalFree)(PVOID hMem);
	BOOL (*AllocateAndInitializeSid)(PSID_IDENTIFIER_AUTHORITY auth, BYTE count, DWORD s0, DWORD s1, DWORD s2, DWORD s3, DWORD s4, DWORD s5, DWORD s6, DWORD s7, PSID *sid);
	PVOID (*FreeSid)(PSID sid);
	BOOL (*CheckTokenMembership)(HANDLE token, PSID sid, BOOL *isMember);
	BOOL (*ImpersonateNamedPipeClient)(HANDLE hPipe);
	BOOL (*RevertToSelf)(VOID);

	HANDLE (*CreateNamedPipeW)(LPCWSTR name, DWORD openMode, DWORD pipeMode, DWORD maxInst, DWORD outBuf, DWORD inBuf, DWORD timeout, LPSECURITY_ATTRIBUTES sa);
	BOOL (*ConnectNamedPipe)(HANDLE hPipe, LPOVERLAPPED ov);
	BOOL (*ReadFile)(HANDLE hFile, LPVOID buf, DWORD len, DWORD *bytesRead, LPOVERLAPPED ov);
	BOOL (*WriteFile)(HANDLE hFile, LPCVOID buf, DWORD len, DWORD *bytesWritten, LPOVERLAPPED ov);
	BOOL (*CancelIoEx)(HANDLE hFile, LPOVERLAPPED ov);
	BOOL (*GetOverlappedResult)(HANDLE hFile, LPOVERLAPPED ov, DWORD *transferred, BOOL wait);
	BOOL (*DisconnectNamedPipe)(HANDLE hPipe);

	HANDLE (*CreateEventW)(LPSECURITY_ATTRIBUTES sa, BOOL manualReset, BOOL initialState, LPCWSTR name);
	BOOL (*SetEvent)(HANDLE hEvent);
	BOOL (*ResetEvent)(HANDLE hEvent);
	DWORD (*WaitForMultipleObjects)(DWORD count, const HANDLE *handles, BOOL waitAll, DWORD timeoutMs);
	DWORD (*WaitForSingleObject)(HANDLE hHandle, DWORD timeoutMs);
	HANDLE (*CreateThread)(LPSECURITY_ATTRIBUTES sa, size_t stackSize, LPTHREAD_START_ROUTINE fn, LPVOID param, DWORD flags, DWORD *tidOut);
	BOOL (*CloseHandle)(HANDLE hObject);
} USB_FAKE_HOOKS;

typedef struct _USB_FAKE_RUNTIME {
	PDEVICE_CONTEXT      defaultDeviceContext;
	USB_FAKE_WAITLOCK   *waitLocks[USB_FAKE_MAX_WAITLOCKS];
	int                  waitLockCount;
	pthread_mutex_t      runtimeLock;
	BOOLEAN              runtimeLockInitialized;
	USHORT               usbVendorId;
	USHORT               usbProductId;
	USB_FAKE_HOOKS       hooks;
} USB_FAKE_RUNTIME;

/* Global shared USB fake runtime instance */
extern USB_FAKE_RUNTIME g_usb_fake;

/* Reset all hooks, destroy tracked wait locks, and restore defaults. */
VOID UsbFakeRuntimeReset(VOID);

/* Destroy a DEVICE_CONTEXT's SRWLOCK if initialized. */
VOID UsbFakeDestroySrwLock(PSRWLOCK lock);
