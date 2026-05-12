/*
 * Copyright (c) 2026 Martin Dimov
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in
 * all copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
 * THE SOFTWARE.
 */

using System;
using System.IO;

namespace SuperPutty.Utils
{
    /// <summary>
    /// Probes the file system for a mintty.exe install. Used both for first-run
    /// defaulting and as a runtime fallback when Settings.MinttyExe is empty or
    /// points to a missing file.
    /// </summary>
    internal static class MinttyLocator
    {
        // Ordered by likelihood on a modern Windows dev machine. Git for Windows comes
        // first because most developers already have it; cygwin/msys2 are kept for
        // completeness so existing setups keep working.
        private static readonly string[] CandidatePaths = new[]
        {
            @"C:\Program Files\Git\usr\bin\mintty.exe",
            @"C:\Program Files (x86)\Git\usr\bin\mintty.exe",
            @"%LOCALAPPDATA%\Programs\Git\usr\bin\mintty.exe",
            @"C:\msys64\usr\bin\mintty.exe",
            @"C:\msys32\usr\bin\mintty.exe",
            @"C:\cygwin64\bin\mintty.exe",
            @"C:\cygwin\bin\mintty.exe",
        };

        /// <summary>
        /// Returns an existing mintty.exe path, or null if none is found.
        /// </summary>
        public static string FindInstalled()
        {
            foreach (string raw in CandidatePaths)
            {
                string expanded = Environment.ExpandEnvironmentVariables(raw);
                if (File.Exists(expanded))
                {
                    return expanded;
                }
            }
            return null;
        }
    }
}
