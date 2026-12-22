using System;
using System.Collections.Generic;

namespace WSAppBak.Tests
{
    public static class Program
    {
        private static readonly List<string> Failures = new List<string>();
        public static int Passed { get; private set; }

        public static int Main()
        {
            Console.WriteLine("WSAppBak unit tests");
            PathSafetyTests.Run();
            PackageSourceTests.Run();
            CertificateServiceTests.Run();
            ValidationTests.Run();
            ManifestSanitizerTests.Run();
            DiskSpaceGuardTests.Run();

            Console.WriteLine();
            Console.WriteLine($"Passed: {Passed}, Failed: {Failures.Count}");
            foreach (var failure in Failures)
                Console.WriteLine("  FAIL " + failure);

            if (Failures.Count > 0)
            {
                Environment.ExitCode = 1;
                return 1;
            }
            return 0;
        }

        public static void Check(bool condition, string name)
        {
            if (condition)
            {
                Passed++;
                Console.WriteLine("  OK   " + name);
            }
            else
            {
                Failures.Add(name);
                Console.WriteLine("  FAIL " + name);
            }
        }

        public static void Throws<T>(Action action, string name) where T : Exception
        {
            try
            {
                action();
                Check(false, name + " (no exception thrown)");
            }
            catch (T)
            {
                Check(true, name);
            }
            catch (Exception ex)
            {
                Check(false, $"{name} (wrong exception: {ex.GetType().Name})");
            }
        }
    }
}
