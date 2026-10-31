/*
 * Run-time check for the bundled FreeRDP (used by bundle_freerdp.py): loads the shim, runs its
 * MD4/RC4 self-test (which pulls in OpenSSL's legacy provider) and fails if any loaded image lives
 * outside the system or the app, e.g. in Homebrew.
 *
 *   check_bundle <path to libsdfreerdp.dylib>
 */
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <stdio.h>
#include <string.h>

int main(int argc, char** argv)
{
	if (argc != 2)
		return 2;
	void* shim = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
	if (!shim)
	{
		fprintf(stderr, "dlopen: %s\n", dlerror());
		return 1;
	}
	int (*selftest)(void) = (int (*)(void))dlsym(shim, "sd_selftest");
	if (!selftest)
	{
		fprintf(stderr, "sd_selftest not exported\n");
		return 1;
	}
	int ok = selftest();

	int outside = 0;
	for (uint32_t i = 0; i < _dyld_image_count(); i++)
	{
		const char* name = _dyld_get_image_name(i);
		if (strncmp(name, "/opt/", 5) == 0 || strncmp(name, "/usr/local/", 11) == 0)
		{
			fprintf(stderr, "loaded from outside the app: %s\n", name);
			outside++;
		}
	}
	if (!ok)
		fprintf(stderr, "self-test failed: MD4/RC4 unavailable (OpenSSL legacy provider not found)\n");
	if (!ok || outside)
		return 1;
	printf("Run-time check: self-test passed, %u images, none from outside the app\n", _dyld_image_count());
	return 0;
}
