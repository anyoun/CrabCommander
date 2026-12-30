// Copyright (C) 2023-2026 Will Thomas
//
// This file is part of Crab Commander.
//
// Crab Commander is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as
// published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version.
//
// Crab Commander is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.

using System.Runtime.InteropServices.JavaScript;
using System.Text;
using System.IO;

namespace CrabCommander.Common;

public class StreamLogger
{
    public static void StartLogStream(ILogger logger, Stream s, CancellationToken? token = null, Action<string>? onChunk = null)
    {
        if(!s.CanRead)
            throw new ArgumentException("StreamLogger does not support reading");
        var t = new Thread(() =>
        {
            const int BUFFER_SIZE = 4096;
            var buffer = new byte[BUFFER_SIZE];
            var chars = new char[BUFFER_SIZE];
            var decoder = Encoding.Default.GetDecoder();
            try
            {
                while (!(token?.IsCancellationRequested ?? false))
                {
                    var count = s.Read(buffer, 0, BUFFER_SIZE);
                    if (count <= 0)
                    {
                        break;
                    }

                    var charCount = decoder.GetChars(buffer, 0, count, chars, 0);
                    if (charCount > 0)
                    {
                        var text = new string(chars, 0, charCount);
                        onChunk?.Invoke(text);
                        logger.Debug($"Read chars: {text}");
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });
        t.Name = "StreamLogger";
        t.IsBackground = true;
        t.Start();
    }
}