// hid_feature_test.c: Host-side KMDF unit tests for AmtPtpHidFilter/Hid.c
// feature report handlers (PtpFilterGetHidFeatures and PtpFilterSetHidFeatures).
//
// Compiles AmtPtpHidFilter/Hid.c directly against tests/wdf_shims/ and verifies
// under GCC/Clang (and ASan/UBSan):
//   1. IOCTL buffer length < sizeof(HID_XFER_PACKET) -> STATUS_BUFFER_TOO_SMALL
//   2. Irp->UserBuffer == NULL -> STATUS_INVALID_DEVICE_REQUEST
//   3. reportBuffer == NULL (both 0 and sufficient reportBufferLen) ->
//      STATUS_INVALID_PARAMETER with Information == 0
//   4. Undersized reportBufferLen (0, 1, sizeof(report) - 1) on heap-allocated
//      exact-size buffers -> STATUS_INVALID_BUFFER_SIZE with Information == 0
//      and zero out-of-bounds reads/writes
//   5. Valid buffers for REPORTID_DEVICE_CAPS, REPORTID_PTPHQA,
//      REPORTID_REPORTMODE, and REPORTID_FUNCSWITCH
//   6. Unsupported reportId -> STATUS_NOT_SUPPORTED with Information == 0

#include <Driver.h>

static int gChecksPassed = 0;
static int gResetThreeFingerDragCalls = 0;
static WDFDEVICE gLastResetDevice = NULL;

#define CHECK(expr) do { \
    if (!(expr)) { \
        fprintf(stderr, "FAIL: %s:%d: %s\n", __FILE__, __LINE__, #expr); \
        abort(); \
    } \
    gChecksPassed++; \
} while (0)

typedef struct _MOCK_OBJECT {
    PVOID Context;
    size_t OutputBufferLength;
    size_t InputBufferLength;
    IRP Irp;
    SIZE_T Information;
    int SetInfoCalls;
} MOCK_OBJECT;

PVOID MockGetContext(WDFOBJECT obj)
{
    return obj ? obj->Context : NULL;
}

VOID WdfRequestGetParameters(WDFREQUEST req, PWDF_REQUEST_PARAMETERS params)
{
    params->Parameters.DeviceIoControl.OutputBufferLength = req->OutputBufferLength;
    params->Parameters.DeviceIoControl.InputBufferLength = req->InputBufferLength;
}

PIRP WdfRequestWdmGetIrp(WDFREQUEST req)
{
    return &req->Irp;
}

VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info)
{
    req->Information = info;
    req->SetInfoCalls++;
}

/* Minimal stubs for other routines in Hid.c not exercised by this suite */
NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    UNREFERENCED_PARAMETER(req);
    *mem = NULL;
    return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfRequestRetrieveOutputBuffer(WDFREQUEST req, SIZE_T minSize, PVOID *buf, SIZE_T *len)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(minSize);
    *buf = NULL;
    if (len != NULL) {
        *len = 0;
    }
    return STATUS_NOT_SUPPORTED;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    UNREFERENCED_PARAMETER(mem);
    UNREFERENCED_PARAMETER(offset);
    UNREFERENCED_PARAMETER(buf);
    UNREFERENCED_PARAMETER(numBytes);
    return STATUS_NOT_SUPPORTED;
}

VOID WdfRequestFormatRequestUsingCurrentType(WDFREQUEST req)
{
    UNREFERENCED_PARAMETER(req);
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(opts);
    return FALSE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req)
{
    UNREFERENCED_PARAMETER(req);
    return STATUS_UNSUCCESSFUL;
}

VOID PtpFilterResetThreeFingerDrag(WDFDEVICE dev)
{
    gResetThreeFingerDragCalls++;
    gLastResetDevice = dev;
}

static VOID InitMockRequest(
    MOCK_OBJECT *req,
    size_t outputLen,
    size_t inputLen,
    PVOID userBuffer)
{
    memset(req, 0, sizeof(*req));
    req->OutputBufferLength = outputLen;
    req->InputBufferLength = inputLen;
    req->Irp.UserBuffer = userBuffer;
}

static VOID TestGetFeatureValidation(WDFDEVICE dev)
{
    MOCK_OBJECT req;
    HID_XFER_PACKET pkt;
    NTSTATUS status;

    /* 1. OutputBufferLength < sizeof(HID_XFER_PACKET) */
    memset(&pkt, 0, sizeof(pkt));
    InitMockRequest(&req, sizeof(HID_XFER_PACKET) - 1, 0, &pkt);
    status = PtpFilterGetHidFeatures(dev, &req);
    CHECK(status == STATUS_BUFFER_TOO_SMALL);
    CHECK(req.Information == 0);
    CHECK(req.SetInfoCalls == 0);

    /* 2. Irp->UserBuffer == NULL */
    InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, NULL);
    status = PtpFilterGetHidFeatures(dev, &req);
    CHECK(status == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(req.Information == 0);
    CHECK(req.SetInfoCalls == 0);

    /* 3. reportBuffer == NULL for DEVICE_CAPS (with 0 and sufficient len) */
    const ULONG capsNullLens[] = { 0, sizeof(PTP_DEVICE_CAPS_FEATURE_REPORT), 256 };
    for (size_t i = 0; i < sizeof(capsNullLens) / sizeof(capsNullLens[0]); i++) {
        pkt.reportId = REPORTID_DEVICE_CAPS;
        pkt.reportBuffer = NULL;
        pkt.reportBufferLen = capsNullLens[i];
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_PARAMETER);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
    }

    /* 4. reportBuffer == NULL for PTPHQA (with 0 and sufficient len) */
    const ULONG hqaNullLens[] = { 0, sizeof(PTP_DEVICE_HQA_CERTIFICATION_REPORT), 512 };
    for (size_t i = 0; i < sizeof(hqaNullLens) / sizeof(hqaNullLens[0]); i++) {
        pkt.reportId = REPORTID_PTPHQA;
        pkt.reportBuffer = NULL;
        pkt.reportBufferLen = hqaNullLens[i];
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_PARAMETER);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
    }

    /* 5. reportBuffer == NULL for unsupported reportId */
    pkt.reportId = 0xFE;
    pkt.reportBuffer = NULL;
    pkt.reportBufferLen = 0;
    InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
    status = PtpFilterGetHidFeatures(dev, &req);
    CHECK(status == STATUS_INVALID_PARAMETER);
    CHECK(req.Information == 0);
    CHECK(req.SetInfoCalls == 0);

    /* 6. Undersized buffers for REPORTID_DEVICE_CAPS (0, 1, sizeof - 1) */
    const ULONG capsShortLens[] = { 0, 1, (ULONG)(sizeof(PTP_DEVICE_CAPS_FEATURE_REPORT) - 1) };
    for (size_t i = 0; i < sizeof(capsShortLens) / sizeof(capsShortLens[0]); i++) {
        size_t allocSize = capsShortLens[i] > 0 ? capsShortLens[i] : 1;
        PUCHAR buf = (PUCHAR)malloc(allocSize);
        CHECK(buf != NULL);
        memset(buf, 0xAA, allocSize);

        pkt.reportId = REPORTID_DEVICE_CAPS;
        pkt.reportBuffer = buf;
        pkt.reportBufferLen = capsShortLens[i];
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_BUFFER_SIZE);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
        CHECK(buf[0] == 0xAA);
        free(buf);
    }

    /* 7. Undersized buffers for REPORTID_PTPHQA (0, 1, sizeof - 1) */
    const ULONG hqaShortLens[] = { 0, 1, (ULONG)(sizeof(PTP_DEVICE_HQA_CERTIFICATION_REPORT) - 1) };
    for (size_t i = 0; i < sizeof(hqaShortLens) / sizeof(hqaShortLens[0]); i++) {
        size_t allocSize = hqaShortLens[i] > 0 ? hqaShortLens[i] : 1;
        PUCHAR buf = (PUCHAR)malloc(allocSize);
        CHECK(buf != NULL);
        memset(buf, 0xBB, allocSize);

        pkt.reportId = REPORTID_PTPHQA;
        pkt.reportBuffer = buf;
        pkt.reportBufferLen = hqaShortLens[i];
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_BUFFER_SIZE);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
        CHECK(buf[0] == 0xBB);
        free(buf);
    }

    /* 8. Valid exact-size buffer for REPORTID_DEVICE_CAPS */
    {
        PTP_DEVICE_CAPS_FEATURE_REPORT *caps =
            (PTP_DEVICE_CAPS_FEATURE_REPORT *)malloc(sizeof(*caps));
        CHECK(caps != NULL);
        memset(caps, 0, sizeof(*caps));

        pkt.reportId = REPORTID_DEVICE_CAPS;
        pkt.reportBuffer = (PUCHAR)caps;
        pkt.reportBufferLen = sizeof(*caps);
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_SUCCESS);
        CHECK(req.Information == sizeof(*caps));
        CHECK(req.SetInfoCalls == 1);
        CHECK(caps->ReportID == REPORTID_DEVICE_CAPS);
        CHECK(caps->MaximumContactPoints == PTP_MAX_CONTACT_POINTS);
        CHECK(caps->ButtonType == PTP_BUTTON_TYPE_CLICK_PAD);
        free(caps);
    }

    /* 9. Valid exact-size buffer for REPORTID_PTPHQA */
    {
        static const UCHAR expectedBlob[] = { DEFAULT_PTP_HQA_BLOB };
        PTP_DEVICE_HQA_CERTIFICATION_REPORT *cert =
            (PTP_DEVICE_HQA_CERTIFICATION_REPORT *)malloc(sizeof(*cert));
        CHECK(cert != NULL);
        memset(cert, 0xCC, sizeof(*cert));

        pkt.reportId = REPORTID_PTPHQA;
        pkt.reportBuffer = (PUCHAR)cert;
        pkt.reportBufferLen = sizeof(*cert);
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_SUCCESS);
        CHECK(req.Information == sizeof(*cert));
        CHECK(req.SetInfoCalls == 1);
        CHECK(cert->ReportID == REPORTID_PTPHQA);
        CHECK(memcmp(cert->CertificationBlob, expectedBlob, sizeof(expectedBlob)) == 0);
        free(cert);
    }

    /* 10. Unsupported reportId with valid non-NULL buffer */
    {
        UCHAR dummy = 0;
        pkt.reportId = 0xFE;
        pkt.reportBuffer = &dummy;
        pkt.reportBufferLen = sizeof(dummy);
        InitMockRequest(&req, sizeof(HID_XFER_PACKET), 0, &pkt);
        status = PtpFilterGetHidFeatures(dev, &req);
        CHECK(status == STATUS_NOT_SUPPORTED);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
    }
}

static VOID TestSetFeatureValidation(WDFDEVICE dev)
{
    MOCK_OBJECT req;
    HID_XFER_PACKET pkt;
    NTSTATUS status;

    /* 1. InputBufferLength < sizeof(HID_XFER_PACKET) */
    memset(&pkt, 0, sizeof(pkt));
    InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET) - 1, &pkt);
    status = PtpFilterSetHidFeatures(dev, &req);
    CHECK(status == STATUS_BUFFER_TOO_SMALL);
    CHECK(req.Information == 0);
    CHECK(req.SetInfoCalls == 0);

    /* 2. Irp->UserBuffer == NULL */
    InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), NULL);
    status = PtpFilterSetHidFeatures(dev, &req);
    CHECK(status == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(req.Information == 0);
    CHECK(req.SetInfoCalls == 0);

    /* 3. reportBuffer == NULL for REPORTMODE, FUNCSWITCH, and unsupported reportId */
    const UCHAR nullReportIds[] = { REPORTID_REPORTMODE, REPORTID_FUNCSWITCH, 0xFE };
    const ULONG nullLens[] = { 0, 1, 16 };
    for (size_t r = 0; r < sizeof(nullReportIds) / sizeof(nullReportIds[0]); r++) {
        for (size_t l = 0; l < sizeof(nullLens) / sizeof(nullLens[0]); l++) {
            pkt.reportId = nullReportIds[r];
            pkt.reportBuffer = NULL;
            pkt.reportBufferLen = nullLens[l];
            InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
            status = PtpFilterSetHidFeatures(dev, &req);
            CHECK(status == STATUS_INVALID_PARAMETER);
            CHECK(req.Information == 0);
            CHECK(req.SetInfoCalls == 0);
        }
    }

    /* 4. Undersized buffers (0 bytes and 1 byte) for REPORTID_REPORTMODE */
    const ULONG modeShortLens[] = { 0, 1 };
    CHECK(sizeof(PTP_DEVICE_INPUT_MODE_REPORT) == 2);
    for (size_t i = 0; i < sizeof(modeShortLens) / sizeof(modeShortLens[0]); i++) {
        size_t allocSize = modeShortLens[i] > 0 ? modeShortLens[i] : 1;
        PUCHAR buf = (PUCHAR)malloc(allocSize);
        CHECK(buf != NULL);
        buf[0] = REPORTID_REPORTMODE;

        pkt.reportId = REPORTID_REPORTMODE;
        pkt.reportBuffer = buf;
        pkt.reportBufferLen = modeShortLens[i];
        InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
        status = PtpFilterSetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_BUFFER_SIZE);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
        free(buf);
    }

    /* 5. Undersized buffers (0 bytes and 1 byte) for REPORTID_FUNCSWITCH */
    const ULONG switchShortLens[] = { 0, 1 };
    CHECK(sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT) == 2);
    for (size_t i = 0; i < sizeof(switchShortLens) / sizeof(switchShortLens[0]); i++) {
        size_t allocSize = switchShortLens[i] > 0 ? switchShortLens[i] : 1;
        PUCHAR buf = (PUCHAR)malloc(allocSize);
        CHECK(buf != NULL);
        buf[0] = REPORTID_FUNCSWITCH;

        pkt.reportId = REPORTID_FUNCSWITCH;
        pkt.reportBuffer = buf;
        pkt.reportBufferLen = switchShortLens[i];
        InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
        status = PtpFilterSetHidFeatures(dev, &req);
        CHECK(status == STATUS_INVALID_BUFFER_SIZE);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
        free(buf);
    }

    /* 6. Valid exact-size buffers for REPORTID_REPORTMODE (Mouse & Windows PTP) */
    const UCHAR modes[] = { PTP_COLLECTION_MOUSE, PTP_COLLECTION_WINDOWS };
    for (size_t i = 0; i < sizeof(modes) / sizeof(modes[0]); i++) {
        PTP_DEVICE_INPUT_MODE_REPORT *report =
            (PTP_DEVICE_INPUT_MODE_REPORT *)malloc(sizeof(*report));
        CHECK(report != NULL);
        report->ReportID = REPORTID_REPORTMODE;
        report->Mode = modes[i];

        pkt.reportId = REPORTID_REPORTMODE;
        pkt.reportBuffer = (PUCHAR)report;
        pkt.reportBufferLen = sizeof(*report);
        InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
        status = PtpFilterSetHidFeatures(dev, &req);
        CHECK(status == STATUS_SUCCESS);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
        free(report);
    }

    /* 7. Valid exact-size buffers for REPORTID_FUNCSWITCH */
    for (UCHAR btn = 0; btn <= 1; btn++) {
        for (UCHAR surf = 0; surf <= 1; surf++) {
            PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT *report =
                (PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT *)malloc(sizeof(*report));
            CHECK(report != NULL);
            memset(report, 0, sizeof(*report));
            report->ReportID = REPORTID_FUNCSWITCH;
            report->ButtonReport = btn;
            report->SurfaceReport = surf;

            pkt.reportId = REPORTID_FUNCSWITCH;
            pkt.reportBuffer = (PUCHAR)report;
            pkt.reportBufferLen = sizeof(*report);
            gResetThreeFingerDragCalls = 0;
            gLastResetDevice = NULL;
            InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
            status = PtpFilterSetHidFeatures(dev, &req);
            CHECK(status == STATUS_SUCCESS);
            CHECK(req.Information == 0);
            CHECK(req.SetInfoCalls == 0);
            if (btn == 0 || surf == 0) {
                CHECK(gResetThreeFingerDragCalls == 1);
                CHECK(gLastResetDevice == dev);
            } else {
                CHECK(gResetThreeFingerDragCalls == 0);
            }
            free(report);
        }
    }

    /* 8. Unsupported reportId with valid non-NULL buffer */
    {
        UCHAR dummy[4] = { 0xFE, 0, 0, 0 };
        pkt.reportId = 0xFE;
        pkt.reportBuffer = dummy;
        pkt.reportBufferLen = sizeof(dummy);
        InitMockRequest(&req, 0, sizeof(HID_XFER_PACKET), &pkt);
        status = PtpFilterSetHidFeatures(dev, &req);
        CHECK(status == STATUS_NOT_SUPPORTED);
        CHECK(req.Information == 0);
        CHECK(req.SetInfoCalls == 0);
    }
}

int main(void)
{
    DEVICE_CONTEXT devCtx;
    MOCK_OBJECT dev;

    memset(&devCtx, 0, sizeof(devCtx));
    memset(&dev, 0, sizeof(dev));
    dev.Context = &devCtx;

    TestGetFeatureValidation(&dev);
    TestSetFeatureValidation(&dev);

    printf("hid_feature_test: all %d checks passed.\n", gChecksPassed);
    return 0;
}
