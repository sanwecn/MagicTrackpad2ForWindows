CC ?= gcc
CFLAGS ?= -std=c11 -Wall -Wextra -Werror -O2
WDK_HDR_FLAGS := -Wno-unknown-pragmas -Wno-missing-braces

COMMON_INC := -I../common/include -Iwin_shims
USB_INC    := -I../AmtPtpDeviceUsbUm/include $(COMMON_INC)
BT_INC     := -I../AmtPtpHidFilter/include $(COMMON_INC)

TARGET := mt2_protocol_test
OBJS   := usb_descriptor_tu.o bt_descriptor_tu.o mt2_protocol_test.o

.PHONY: all test clean

all: $(TARGET)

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

test: $(TARGET)
	./$(TARGET)

clean:
	rm -f $(OBJS) $(TARGET) $(TARGET).exe *.obj
