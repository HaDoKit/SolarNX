#---------------------------------------------------------------------------------
.SUFFIXES:
#---------------------------------------------------------------------------------

ifeq ($(strip $(DEVKITPRO)),)
$(error "Please set DEVKITPRO in your environment. export DEVKITPRO=<path to>/devkitpro")
endif

TOPDIR ?= $(CURDIR)
# Single source of truth for the version: ../VERSION (also read by SolarNX.csproj and installer.iss).
# Set before switch_rules, which falls back to 1.0.0 when APP_VERSION is empty.
#
# Both reads below go through tr -d '\r': on a Windows checkout these two files land on disk as CRLF
# (no .gitattributes, so core.autocrlf decides) and cat used to carry the CR straight into the value -
# -DSOLARNX_PROTOCOL_MINOR=1\r then poisoned every compile that used the macro (control.c's
# supportsControl, which computes SOLARNX_PROTOCOL_MINOR >= 1, was the first to break the build).
# Stripping the CR at the read keeps the value clean no matter what the checkout did to the line
# endings, and $(strip) handles the rest.
APP_VERSION	:=	$(strip $(shell tr -d '\r' < "$(TOPDIR)/../VERSION"))
# Wire protocol "major.minor" (../PROTOCOL, also read by SolarNX.csproj and the release workflow) -
# see control/control.h for what the two numbers mean.
APP_PROTOCOL	:=	$(strip $(shell tr -d '\r' < "$(TOPDIR)/../PROTOCOL"))
# Fallbacks for a checkout without ../VERSION or ../PROTOCOL (or a PROTOCOL line without a dot,
# which would leave PROTOCOL_MINOR empty below): an empty value used to reach the CFLAGS as
# -DSOLARNX_VERSION= / -DSOLARNX_PROTOCOL_MINOR= and poison every compile that used the macro.
# These defaults apply only when a read came up missing or empty - a real file still wins.
ifeq ($(strip $(APP_VERSION)),)
APP_VERSION	:=	0.0.0
endif
ifeq ($(strip $(APP_PROTOCOL)),)
APP_PROTOCOL	:=	1.0
endif
PROTOCOL_MAJOR	:=	$(word 1,$(subst ., ,$(APP_PROTOCOL)))
PROTOCOL_MINOR	:=	$(word 2,$(subst ., ,$(APP_PROTOCOL)))
include $(DEVKITPRO)/libnx/switch_rules

#---------------------------------------------------------------------------------
# TARGET is the name of the output
# BUILD is the directory where object files & intermediate files will be placed
# SOURCES is a list of directories containing source code
# DATA is a list of directories containing data files
# INCLUDES is a list of directories containing header files
# ROMFS is the directory containing data to be added to RomFS, relative to the Makefile (Optional)
#---------------------------------------------------------------------------------
# DEBUG=1 (or `make debug`) builds a separate -debug.nro with -Og and -DDEBUG, isolated in its own
# build_debug/ object directory so debug/release object files never mix on an incremental build.
# With DEBUG defined, common/logger's solarnxLoggerInit() calls nxlinkStdio() so solarnxLog()
# output streams back to the PC live when launched via `nxlink -s` through hbmenu's netloader -
# see common/logger/logger.c.
DEBUG ?= 0

ifeq ($(DEBUG),1)
	TARGET	:=	SolarNX-Switch-debug
	BUILD	:=	build_debug
else
	TARGET	:=	SolarNX-Switch
	BUILD	:=	build
endif

SOURCES		:=	. audio input network video menu common/logger common/fontcache common/appstate common/lang common/rs library settings transport control discovery
DATA		:=	data
INCLUDES	:=	.
# App-selection menu icons (menu.c) - see romfs/icons/.
ROMFS		:=	romfs

APP_TITLE	:=	SolarNX
APP_AUTHOR	:=	SolarNX

#---------------------------------------------------------------------------------
# options for code generation
#---------------------------------------------------------------------------------
ARCH	:=	-march=armv8-a+crc+crypto -mtune=cortex-a57 -mtp=soft -fPIE

CFLAGS	:=	-g -Wall -ffunction-sections \
			$(ARCH) $(DEFINES) -DSOLARNX_VERSION=\"$(APP_VERSION)\" \
			-DSOLARNX_PROTOCOL_MAJOR=$(PROTOCOL_MAJOR) -DSOLARNX_PROTOCOL_MINOR=$(PROTOCOL_MINOR) \
			`$(PREFIX)pkg-config --cflags sdl2 SDL2_ttf SDL2_image SDL2_gfx libavformat libavcodec libavutil libswresample libswscale opusfile`

ifeq ($(DEBUG),1)
	CFLAGS	+=	-Og -DDEBUG
else
	CFLAGS	+=	-O2
endif

CFLAGS	+=	$(INCLUDE) -D__SWITCH__

# Testing-build auto-pick switch (consumed by main.c/menu.c): `make TEST_AUTOPICK=1` adds
# -DSOLARNX_TEST_AUTOPICK=1 to every compile, which arms the app-selection menu to pick the Steam
# tile by itself (the Ryubing emulator's guest input is unreliable - see menu.c's
# runAppSelectMenu). Never set for a regular build - no production behaviour changes.
TEST_AUTOPICK	?=
ifneq ($(strip $(TEST_AUTOPICK)),)
CFLAGS	+=	-DSOLARNX_TEST_AUTOPICK=1
endif

CXXFLAGS	:= $(CFLAGS) -fno-rtti -fno-exceptions

ASFLAGS	:=	-g $(ARCH)
LDFLAGS	=	-specs=$(DEVKITPRO)/libnx/switch.specs -g $(ARCH) -Wl,-Map,$(notdir $*.map)

LIBS	:=	`$(PREFIX)pkg-config --libs sdl2 SDL2_ttf SDL2_image SDL2_gfx libavformat libavcodec libavutil libswresample libswscale opusfile` \
			-lnx

#---------------------------------------------------------------------------------
# list of directories containing libraries, this must be the top level containing
# include and lib
#---------------------------------------------------------------------------------
LIBDIRS	:= $(PORTLIBS) $(LIBNX)

#---------------------------------------------------------------------------------
# no real need to edit anything past this point unless you need to add additional
# rules for different file extensions
#---------------------------------------------------------------------------------
ifneq ($(BUILD),$(notdir $(CURDIR)))
#---------------------------------------------------------------------------------

export OUTPUT	:=	$(CURDIR)/$(TARGET)
export TOPDIR	:=	$(CURDIR)

export VPATH	:=	$(foreach dir,$(SOURCES),$(CURDIR)/$(dir)) \
			$(foreach dir,$(DATA),$(CURDIR)/$(dir))

export DEPSDIR	:=	$(CURDIR)/$(BUILD)

CFILES		:=	$(foreach dir,$(SOURCES),$(notdir $(wildcard $(dir)/*.c)))
CPPFILES	:=	$(foreach dir,$(SOURCES),$(notdir $(wildcard $(dir)/*.cpp)))
SFILES		:=	$(foreach dir,$(SOURCES),$(notdir $(wildcard $(dir)/*.s)))
BINFILES	:=	$(foreach dir,$(DATA),$(notdir $(wildcard $(dir)/*.*)))

#---------------------------------------------------------------------------------
# use CXX for linking C++ projects, CC for standard C
#---------------------------------------------------------------------------------
ifeq ($(strip $(CPPFILES)),)
#---------------------------------------------------------------------------------
	export LD	:=	$(CC)
#---------------------------------------------------------------------------------
else
#---------------------------------------------------------------------------------
	export LD	:=	$(CXX)
#---------------------------------------------------------------------------------
endif
#---------------------------------------------------------------------------------

export OFILES_BIN	:=	$(addsuffix .o,$(BINFILES))
export OFILES_SRC	:=	$(CPPFILES:.cpp=.o) $(CFILES:.c=.o) $(SFILES:.s=.o)
export OFILES 	:=	$(OFILES_BIN) $(OFILES_SRC)
export HFILES_BIN	:=	$(addsuffix .h,$(subst .,_,$(BINFILES)))

export INCLUDE	:=	$(foreach dir,$(INCLUDES),-I$(CURDIR)/$(dir)) \
			$(foreach dir,$(LIBDIRS),-I$(dir)/include) \
			-I$(CURDIR)/$(BUILD)

export LIBPATHS	:=	$(foreach dir,$(LIBDIRS),-L$(dir)/lib)

ifeq ($(strip $(ICON)),)
	icons := $(wildcard *.jpg)
	ifneq (,$(findstring $(TARGET).jpg,$(icons)))
		export APP_ICON := $(TOPDIR)/$(TARGET).jpg
	else
		ifneq (,$(findstring icon.jpg,$(icons)))
			export APP_ICON := $(TOPDIR)/icon.jpg
		endif
	endif
else
	export APP_ICON := $(TOPDIR)/$(ICON)
endif

ifeq ($(strip $(NO_ICON)),)
	export NROFLAGS += --icon=$(APP_ICON)
endif

ifeq ($(strip $(NO_NACP)),)
	export NROFLAGS += --nacp=$(CURDIR)/$(TARGET).nacp
endif

ifneq ($(ROMFS),)
	export NROFLAGS += --romfsdir=$(CURDIR)/$(ROMFS)
endif

# On demand only (not part of `all`): a raw exefs PFS0 .nsp (elf2nso + npdmtool + build_pfs0,
# all three from switch_rules' own built-in %.nso/%.npdm/%.nsp pattern rules below) for
# Atmosphere's atmosphere/contents/<TitleID>/ content-override mechanism. Not a retail-style,
# Tinfoil-installable NSP with its own Album icon (that needs NCA packing via hacBrewPack, not set
# up here) - see exheader.json's own comment for the caveats on the permission set.
export APP_JSON := $(TOPDIR)/exheader.json

# Testing-build font switch (consumed by menu/fonts.c): `make EMBEDDED_FONTS=1` drops a marker
# file into romfs/fonts/, which makes the client never touch the OS shared-font service - the
# Ryubing emulator without firmware dies with an unhandled exception on any pl font request, so its
# test builds swap every UI font for the bundled romfs FallbackSans.ttf. The marker must never ship
# in a regular build (real hardware would silently lose its good shared fonts too), so a plain
# `make` deletes it again. Because the romfs image is packed into the .nro at link time, a mode
# change between builds also removes the previous .nro to force a re-pack with the current marker
# state (a stamp records the last build's mode - without it, switching modes would silently keep
# the old marker inside the already-linked .nro).
# The target itself is defined further down - make's default goal is the FIRST non-pattern target
# in the file, so it must not end up ahead of `all`.
EMBEDDED_FONTS	?=
ROMFS_EMBEDDED_MARKER	:=	romfs/fonts/embedded-only
EMBEDDED_MODE_STAMP	:=	$(BUILD)/embedded-fonts.mode
LAST_EMBEDDED_MODE	:=	$(strip $(shell cat $(EMBEDDED_MODE_STAMP) 2>/dev/null))
ifneq ($(strip $(EMBEDDED_FONTS)),$(LAST_EMBEDDED_MODE))
EMBEDDED_MODE_CHANGED	:=	1
else
EMBEDDED_MODE_CHANGED	:=	0
endif

# And the same stamp for the auto-pick flag - but it is consumed at COMPILE time (the romfs
# marker above is packed into the .nro at link time), and .d files record includes, not command
# lines, so a flipped TEST_AUTOPICK would otherwise leave every object file silently stale. This
# stamp ends up a prerequisite of every object (see the inner half), so rewriting it recompiles
# everything with the current define state and the deleted .nro is packed again afterwards.
AUTOPICK_MODE_STAMP	:=	$(BUILD)/autopick.mode
LAST_AUTOPICK_MODE	:=	$(strip $(shell cat $(AUTOPICK_MODE_STAMP) 2>/dev/null))
ifneq ($(strip $(TEST_AUTOPICK)),$(LAST_AUTOPICK_MODE))
AUTOPICK_MODE_CHANGED	:=	1
else
AUTOPICK_MODE_CHANGED	:=	0
endif

.PHONY: $(BUILD) clean all debug embedded-fonts autopick-mode

#---------------------------------------------------------------------------------
all: $(BUILD)

debug:
	@$(MAKE) --no-print-directory DEBUG=1

# Runs on every build (phony) - the marker is dropped or removed before the recursive make packs
# the romfs into the .nro, and a mode change forces the .nro to be re-packed (see the comment above).
embedded-fonts:
ifneq ($(strip $(EMBEDDED_FONTS)),)
	@echo embedded-only font marker enabled
	@echo '# marks a testing build: never touch the OS shared fonts (emulator without firmware crashes on the pl font service)' > $(ROMFS_EMBEDDED_MARKER)
else
	@rm -f $(ROMFS_EMBEDDED_MARKER)
endif
ifeq ($(EMBEDDED_MODE_CHANGED),1)
	@rm -f SolarNX-Switch.nro SolarNX-Switch-debug.nro
	@mkdir -p $(BUILD)
	@printf '%s\n' '$(strip $(EMBEDDED_FONTS))' > $(EMBEDDED_MODE_STAMP)
endif

# Runs on every build (phony): guarantees the stamp file exists (a fresh tree reads "" either way,
# same as the empty first line written here), and on a mode change rewrites it - the inner half's
# object files are prerequisite on it and recompile, then the deleted .nro is packed again.
autopick-mode:
	@mkdir -p $(BUILD)
	@[ -f $(AUTOPICK_MODE_STAMP) ] || printf '\n' > $(AUTOPICK_MODE_STAMP)
ifeq ($(AUTOPICK_MODE_CHANGED),1)
	@rm -f SolarNX-Switch.nro SolarNX-Switch-debug.nro
	@printf '%s\n' '$(strip $(TEST_AUTOPICK))' > $(AUTOPICK_MODE_STAMP)
endif

$(BUILD): embedded-fonts autopick-mode
	@[ -d $@ ] || mkdir -p $@
	@$(MAKE) --no-print-directory -C $(BUILD) -f $(CURDIR)/Makefile

#---------------------------------------------------------------------------------
clean:
	@echo clean ...
	@rm -fr build build_debug \
		SolarNX-Switch.nro SolarNX-Switch.nacp SolarNX-Switch.elf SolarNX-Switch.nso SolarNX-Switch.npdm SolarNX-Switch.nsp \
		SolarNX-Switch-debug.nro SolarNX-Switch-debug.nacp SolarNX-Switch-debug.elf SolarNX-Switch-debug.nso SolarNX-Switch-debug.npdm SolarNX-Switch-debug.nsp \
		$(ROMFS_EMBEDDED_MARKER)

#---------------------------------------------------------------------------------
else
.PHONY:	all

DEPENDS	:=	$(OFILES:.o=.d)

#---------------------------------------------------------------------------------
# main targets
#---------------------------------------------------------------------------------
# .nro only. The raw exefs .nsp that switch_rules can also build (APP_JSON/exheader.json below) is
# NOT an installable package - no content meta - so DBI rejects it with "Content meta not found";
# confirmed live, it got mistaken for the HOME-menu tile. The tile is SolarNX-Forwarder.nsp from
# tools/build-forwarder.ps1. `make SolarNX-Switch.nsp` still builds the exefs image on demand.
all	:	$(OUTPUT).nro

ifeq ($(strip $(NO_NACP)),)
$(OUTPUT).nro	:	$(OUTPUT).elf $(OUTPUT).nacp
else
$(OUTPUT).nro	:	$(OUTPUT).elf
endif

$(OUTPUT).elf	:	$(OFILES)

$(OFILES_SRC)	: $(HFILES_BIN)

# Testing-build auto-pick (TEST_AUTOPICK=1 / -DSOLARNX_TEST_AUTOPICK): recompile every object
# whenever the mode stamp is newer - nothing else tracks a changed -D define (.d files record
# includes, not command lines). autopick-mode above keeps the stamp existing at all times, so a
# build whose mode hasn't changed pays nothing here.
$(OFILES)	: $(TOPDIR)/$(BUILD)/autopick.mode

#---------------------------------------------------------------------------------
# you need a rule like this for each extension you use as binary data
#---------------------------------------------------------------------------------
%.bin.o	%_bin.h :	%.bin
#---------------------------------------------------------------------------------
	@echo $(notdir $<)
	@$(bin2o)

-include $(DEPENDS)

#---------------------------------------------------------------------------------------
endif
#---------------------------------------------------------------------------------------
