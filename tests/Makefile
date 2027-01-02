CC ?= gcc
CFLAGS ?= -std=c11 -Wall -Wextra -Werror -O2
ASAN_CFLAGS ?= -std=c11 -Wall -Wextra -Werror -O1 -g -fsanitize=address,undefined
WDK_HDR_FLAGS := -Wno-unknown-pragmas -Wno-missing-braces
POOL_WDK_FLAGS := $(WDK_HDR_FLAGS) -Wno-multichar -Wno-unused-variable
HID_WDK_FLAGS := $(POOL_WDK_FLAGS) -Wno-unused-but-set-variable -Wno-incompatible-pointer-types

COMMON_INC := -I../common/include -Iwin_shims
USB_INC    := -I../AmtPtpDeviceUsbUm/include $(COMMON_INC)
USB_UMDF_INC := -Iusb_umdf_shims -I../AmtPtpDeviceUsbUm/include $(COMMON_INC)
USB_UMDF_FLAGS := $(POOL_WDK_FLAGS) -Wno-unused-but-set-variable -Wno-unused-function
BT_INC     := -I../AmtPtpHidFilter/include $(COMMON_INC)
POOL_INC   := -Iwdf_shims -I../AmtPtpHidFilter/include -I../common/include

TARGET := mt2_protocol_test
OBJS   := usb_descriptor_tu.o bt_descriptor_tu.o mt2_protocol_test.o

POOL_TARGET := hid_read_pool_test
POOL_OBJS   := hid_pool_device.o hid_pool_input.o hid_pool_control.o hid_pool_battery.o wdf_fake_runtime.o hid_read_pool_test.o
POOL_SHIMS  := $(wildcard wdf_shims/*.h) $(wildcard wdf_shims/*.tmh)

RELOAD_TARGET := haptic_reload_test
RELOAD_OBJS   := hid_pool_device.o haptic_reload_control.o wdf_fake_runtime.o haptic_reload_test.o

BT_PARITY_TARGET := bt_parity_test
BT_PARITY_OBJS   := hid_pool_device.o hid_pool_input.o bt_parity_hid.o wdf_fake_runtime.o bt_parity_test.o

TIMER_TARGET := timer_teardown_test
TIMER_OBJS   := hid_pool_device.o hid_pool_input.o hid_pool_control.o hid_pool_battery.o wdf_fake_runtime.o timer_teardown_test.o

HID_FEATURE_TARGET := hid_feature_test
HID_FEATURE_OBJS   := hid_feature_hid.o wdf_fake_runtime.o hid_feature_test.o

USB_UMDF_SHIMS := $(wildcard usb_umdf_shims/*.h) $(wildcard usb_umdf_shims/*.tmh)

USB_INT_TARGET := usb_input_interrupt_test
USB_INT_OBJS   := usb_input_interrupt.o usb_fake_runtime.o usb_input_interrupt_test.o

USB_POWER_TARGET := usb_power_recovery_test
USB_POWER_OBJS   := usb_device.o usb_hid.o usb_fake_runtime.o usb_power_recovery_test.o

CONCURRENCY_TARGET := input_concurrency_test
CONCURRENCY_OBJS   := hid_pool_input.o wdf_fake_runtime.o input_concurrency_test.o

USB_CONCURRENCY_TARGET := usb_input_concurrency_test
USB_CONCURRENCY_OBJS   := usb_input_interrupt.o usb_fake_runtime.o usb_input_concurrency_test.o

TFD_TARGET := test_three_finger_drag

PIPE_TARGET := test_control_panel_pipe
PIPE_OBJS   := usb_control_panel.o usb_fake_runtime.o test_control_panel_pipe.o

TSAN_CFLAGS := -std=c11 -Wall -Wextra -Werror -O1 -g -fsanitize=thread

.PHONY: all test test-asan tsan clean

all: $(TARGET) $(POOL_TARGET) $(RELOAD_TARGET) $(BT_PARITY_TARGET) $(TIMER_TARGET) $(HID_FEATURE_TARGET) $(USB_INT_TARGET) $(USB_POWER_TARGET) $(CONCURRENCY_TARGET) $(USB_CONCURRENCY_TARGET) $(TFD_TARGET) $(PIPE_TARGET)

usb_descriptor_tu.o: usb_descriptor_tu.c win_shims/win_compat.h win_shims/hidport.h \
	../AmtPtpDeviceUsbUm/include/Hid.h ../AmtPtpDeviceUsbUm/include/StaticHidRegistry.h \
	../common/include/HidCommon.h ../common/include/WindowsHidCommon.h \
	../common/include/MagicTrackpad2Descriptor.h ../common/include/PtpProtocol.h
	$(CC) $(CFLAGS) $(WDK_HDR_FLAGS) $(USB_INC) -c usb_descriptor_tu.c -o $@

bt_descriptor_tu.o: bt_descriptor_tu.c win_shims/win_compat.h win_shims/hidport.h \
	../AmtPtpHidFilter/include/HidCommon.h ../AmtPtpHidFilter/include/Metadata/StaticHidRegistry.h \
	../common/include/HidCommon.h ../common/include/WindowsHidCommon.h \
	../common/include/MagicTrackpad2Descriptor.h ../common/include/PtpProtocol.h
	$(CC) $(CFLAGS) $(WDK_HDR_FLAGS) $(BT_INC) -c bt_descriptor_tu.c -o $@

mt2_protocol_test.o: mt2_protocol_test.c golden_descriptors.h win_shims/win_compat.h \
	../common/include/HidCommon.h ../common/include/WindowsHidCommon.h \
	../common/include/MagicTrackpad2Descriptor.h ../common/include/PtpProtocol.h \
	../common/include/Mt2Decoder.h
	$(CC) $(CFLAGS) $(WDK_HDR_FLAGS) $(COMMON_INC) -c mt2_protocol_test.c -o $@

$(TARGET): $(OBJS)
	$(CC) $(CFLAGS) $(OBJS) -o $@

wdf_fake_runtime.o: wdf_shims/wdf_fake_runtime.c wdf_shims/wdf_fake_runtime.h \
	../AmtPtpHidFilter/include/Driver.h ../AmtPtpHidFilter/include/Device.h \
	../AmtPtpHidFilter/include/ControlDevice.h ../AmtPtpHidFilter/include/Input.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c wdf_shims/wdf_fake_runtime.c -o $@

hid_pool_device.o: ../AmtPtpHidFilter/Device.c ../AmtPtpHidFilter/include/Device.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/Device.c -o $@

hid_pool_input.o: ../AmtPtpHidFilter/Input.c ../AmtPtpHidFilter/include/Device.h \
	../AmtPtpHidFilter/include/Input.h ../common/include/Mt2Decoder.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/Input.c -o $@

hid_pool_control.o: ../AmtPtpHidFilter/ControlDevice.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/Device.h ../AmtPtpHidFilter/include/ControlDevice.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/ControlDevice.c -o $@

hid_pool_battery.o: ../AmtPtpHidFilter/Battery.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/Device.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/Battery.c -o $@

hid_read_pool_test.o: hid_read_pool_test.c ../AmtPtpHidFilter/include/Device.h \
	../AmtPtpHidFilter/include/Input.h ../AmtPtpHidFilter/include/ControlDevice.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c hid_read_pool_test.c -o $@

$(POOL_TARGET): $(POOL_OBJS)
	$(CC) $(CFLAGS) -pthread $(POOL_OBJS) -o $@

haptic_reload_control.o: ../AmtPtpHidFilter/ControlDevice.c ../AmtPtpHidFilter/include/ControlDevice.h \
	../AmtPtpHidFilter/include/Driver.h ../AmtPtpHidFilter/include/Device.h $(POOL_SHIMS) wdf_shims/ControlDevice.tmh
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/ControlDevice.c -o $@

haptic_reload_test.o: haptic_reload_test.c ../AmtPtpHidFilter/include/ControlDevice.h \
	../AmtPtpHidFilter/include/Driver.h ../AmtPtpHidFilter/include/Device.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c haptic_reload_test.c -o $@

$(RELOAD_TARGET): $(RELOAD_OBJS)
	$(CC) $(CFLAGS) -pthread $(RELOAD_OBJS) -o $@

bt_parity_hid.o: ../AmtPtpHidFilter/Hid.c ../AmtPtpHidFilter/include/Device.h \
	../AmtPtpHidFilter/include/HidMiniport.h $(POOL_SHIMS) wdf_shims/Hid.tmh
	$(CC) $(CFLAGS) $(HID_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/Hid.c -o $@

bt_parity_test.o: bt_parity_test.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/Device.h ../AmtPtpHidFilter/include/HidMiniport.h \
	../AmtPtpHidFilter/include/Input.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c bt_parity_test.c -o $@

$(BT_PARITY_TARGET): $(BT_PARITY_OBJS)
	$(CC) $(CFLAGS) -pthread $(BT_PARITY_OBJS) -o $@

timer_teardown_test.o: timer_teardown_test.c ../AmtPtpHidFilter/include/Device.h \
	../AmtPtpHidFilter/include/Input.h ../AmtPtpHidFilter/include/ControlDevice.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c timer_teardown_test.c -o $@

$(TIMER_TARGET): $(TIMER_OBJS)
	$(CC) $(CFLAGS) -pthread $(TIMER_OBJS) -o $@

hid_feature_hid.o: ../AmtPtpHidFilter/Hid.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/HidMiniport.h ../common/include/PtpProtocol.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(HID_WDK_FLAGS) $(POOL_INC) -c ../AmtPtpHidFilter/Hid.c -o $@

hid_feature_test.o: hid_feature_test.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/HidMiniport.h ../common/include/PtpProtocol.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c hid_feature_test.c -o $@

$(HID_FEATURE_TARGET): $(HID_FEATURE_OBJS)
	$(CC) $(CFLAGS) -pthread $(HID_FEATURE_OBJS) -o $@

usb_fake_runtime.o: usb_umdf_shims/usb_fake_runtime.c $(USB_UMDF_SHIMS) \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/ControlPanel.h \
	../AmtPtpDeviceUsbUm/include/Queue.h
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c usb_umdf_shims/usb_fake_runtime.c -o $@

usb_device.o: ../AmtPtpDeviceUsbUm/Device.c \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/ControlPanel.h \
	../AmtPtpDeviceUsbUm/include/Queue.h ../common/ThreeFingerDrag.h $(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -Wno-unused-parameter -pthread $(USB_UMDF_INC) -c ../AmtPtpDeviceUsbUm/Device.c -o $@

usb_hid.o: ../AmtPtpDeviceUsbUm/Hid.c \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/StaticHidRegistry.h \
	$(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c ../AmtPtpDeviceUsbUm/Hid.c -o $@

usb_input_interrupt.o: ../AmtPtpDeviceUsbUm/InputInterrupt.c \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../common/include/Mt2Decoder.h \
	../common/ThreeFingerDrag.h $(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c ../AmtPtpDeviceUsbUm/InputInterrupt.c -o $@

usb_control_panel.o: ../AmtPtpDeviceUsbUm/ControlPanel.c \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/ControlPanel.h \
	$(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c ../AmtPtpDeviceUsbUm/ControlPanel.c -o $@

usb_input_interrupt_test.o: usb_input_interrupt_test.c \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/Device.h ../common/include/Mt2Decoder.h \
	../common/ThreeFingerDrag.h $(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c usb_input_interrupt_test.c -o $@

$(USB_INT_TARGET): $(USB_INT_OBJS)
	$(CC) $(CFLAGS) -pthread $(USB_INT_OBJS) -o $@

usb_power_recovery_test.o: usb_power_recovery_test.c \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/Hid.h \
	../AmtPtpDeviceUsbUm/include/AppleDefinition.h $(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c usb_power_recovery_test.c -o $@

$(USB_POWER_TARGET): $(USB_POWER_OBJS)
	$(CC) $(CFLAGS) -pthread $(USB_POWER_OBJS) -o $@

input_concurrency_test.o: input_concurrency_test.c ../AmtPtpHidFilter/include/Driver.h \
	../AmtPtpHidFilter/include/Device.h ../AmtPtpHidFilter/include/Input.h \
	../common/include/Mt2Decoder.h $(POOL_SHIMS)
	$(CC) $(CFLAGS) $(POOL_WDK_FLAGS) $(POOL_INC) -pthread -c input_concurrency_test.c -o $@

$(CONCURRENCY_TARGET): $(CONCURRENCY_OBJS)
	$(CC) $(CFLAGS) -pthread $(CONCURRENCY_OBJS) -o $@

usb_input_concurrency_test.o: usb_input_concurrency_test.c \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/AppleDefinition.h \
	../common/include/Mt2Decoder.h ../common/include/PtpProtocol.h ../common/ThreeFingerDrag.h \
	$(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c usb_input_concurrency_test.c -o $@

$(USB_CONCURRENCY_TARGET): $(USB_CONCURRENCY_OBJS)
	$(CC) $(CFLAGS) -pthread $(USB_CONCURRENCY_OBJS) -o $@

$(TFD_TARGET): test_three_finger_drag.c ../common/ThreeFingerDrag.h
	$(CC) $(CFLAGS) -I../common test_three_finger_drag.c -o $@

test_control_panel_pipe.o: test_control_panel_pipe.c \
	../AmtPtpDeviceUsbUm/include/Device.h ../AmtPtpDeviceUsbUm/include/ControlPanel.h \
	$(USB_UMDF_SHIMS)
	$(CC) $(CFLAGS) $(USB_UMDF_FLAGS) -pthread $(USB_UMDF_INC) -c test_control_panel_pipe.c -o $@

$(PIPE_TARGET): $(PIPE_OBJS)
	$(CC) $(CFLAGS) -pthread $(PIPE_OBJS) -o $@

test: $(TARGET) $(POOL_TARGET) $(RELOAD_TARGET) $(BT_PARITY_TARGET) $(TIMER_TARGET) $(HID_FEATURE_TARGET) $(USB_INT_TARGET) $(USB_POWER_TARGET) $(CONCURRENCY_TARGET) $(USB_CONCURRENCY_TARGET) $(TFD_TARGET) $(PIPE_TARGET)
	./$(TARGET)
	./$(POOL_TARGET)
	./$(RELOAD_TARGET)
	./$(BT_PARITY_TARGET)
	./$(TIMER_TARGET)
	./$(HID_FEATURE_TARGET)
	./$(USB_INT_TARGET)
	./$(USB_POWER_TARGET)
	./$(CONCURRENCY_TARGET)
	./$(USB_CONCURRENCY_TARGET)
	./$(TFD_TARGET)
	./$(PIPE_TARGET)

test-asan:
	$(MAKE) clean
	$(MAKE) CC="$(CC)" CFLAGS="$(ASAN_CFLAGS)" test

tsan:
	$(MAKE) clean
	$(MAKE) CC="$(CC)" CFLAGS="$(TSAN_CFLAGS)" test
	$(MAKE) clean

clean:
	rm -f wdf_fake_runtime.o $(OBJS) $(TARGET) $(TARGET).exe $(POOL_OBJS) $(POOL_TARGET) $(POOL_TARGET).exe $(RELOAD_OBJS) $(RELOAD_TARGET) $(RELOAD_TARGET).exe $(BT_PARITY_OBJS) $(BT_PARITY_TARGET) $(BT_PARITY_TARGET).exe $(TIMER_OBJS) $(TIMER_TARGET) $(TIMER_TARGET).exe $(HID_FEATURE_OBJS) $(HID_FEATURE_TARGET) $(HID_FEATURE_TARGET).exe $(USB_INT_OBJS) $(USB_INT_TARGET) $(USB_INT_TARGET).exe $(USB_POWER_OBJS) $(USB_POWER_TARGET) $(USB_POWER_TARGET).exe $(CONCURRENCY_OBJS) $(CONCURRENCY_TARGET) $(CONCURRENCY_TARGET).exe $(USB_CONCURRENCY_OBJS) $(USB_CONCURRENCY_TARGET) $(USB_CONCURRENCY_TARGET).exe $(TFD_TARGET) $(TFD_TARGET).exe $(PIPE_OBJS) $(PIPE_TARGET) $(PIPE_TARGET).exe *.obj
