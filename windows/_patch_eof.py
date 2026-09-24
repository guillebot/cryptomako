from pathlib import Path
import re
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.CfApi\CloudFilesProvider.cs")
t = p.read_text(encoding="utf-8")
nl = "\r\n" if "\r\n" in t else "\n"

# Soften EOF: offset == length OR offset past end within estimated overshoot -> empty success
old = """            var offset = parameters.FetchData.RequiredFileOffset;
            var length = parameters.FetchData.RequiredLength;
            // EOF: Windows may ask at offset==Length with length>0 after estimating size.
            if (offset < 0 || offset > clear.LongLength)
                throw new InvalidOperationException("bad fetch offset " + offset + " len=" + clear.LongLength);
            var available = clear.LongLength - offset;
            var toSend = (long)Math.Min((ulong)available, length > 0 ? (ulong)length : (ulong)available);
            if (toSend < 0) toSend = 0;"""

new = """            var offset = parameters.FetchData.RequiredFileOffset;
            var length = parameters.FetchData.RequiredLength;
            if (offset < 0)
                throw new InvalidOperationException("bad fetch offset " + offset + " len=" + clear.LongLength);
            // Soft EOF: placeholder FileSize (EstimateCleartextSize) can be slightly high, or
            // readers probe at/past end. Never fail-closed on overshoot — return empty success.
            if (offset >= clear.LongLength)
            {
                TransferDataEmptySuccess(info, offset);
                return;
            }
            var available = clear.LongLength - offset;
            var toSend = (long)Math.Min((ulong)available, length > 0 ? (ulong)length : (ulong)available);
            if (toSend < 0) toSend = 0;"""

if old not in t:
    raise SystemExit("offset block missing")
t = t.replace(old, new, 1)

# Replace duplicate empty transfer at end with helper call; add helper
old_empty = """            // Empty success transfer when toSend==0 (EOF).
            if (toSend == 0)
            {
                var opInfo = new CF_OPERATION_INFO
                {
                    StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                    Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                    ConnectionKey = info.ConnectionKey,
                    TransferKey = info.TransferKey,
                };
                var opParams = CF_OPERATION_PARAMETERS.Create(
                    new CF_OPERATION_PARAMETERS.TRANSFERDATA
                    {
                        Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                        CompletionStatus = NTStatus.STATUS_SUCCESS,
                        Buffer = IntPtr.Zero,
                        Offset = offset,
                        Length = 0,
                    });
                CfExecute(opInfo, ref opParams).ThrowIfFailed();
            }"""
new_empty = """            // Empty success transfer when toSend==0 (EOF).
            if (toSend == 0)
                TransferDataEmptySuccess(info, offset);"""
if old_empty not in t:
    raise SystemExit("empty block missing")
t = t.replace(old_empty, new_empty, 1)

# Insert helper before TryPutHydrateCache
helper = """    private static void TransferDataEmptySuccess(in CF_CALLBACK_INFO info, long offset)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
        };
        var opParams = CF_OPERATION_PARAMETERS.Create(
            new CF_OPERATION_PARAMETERS.TRANSFERDATA
            {
                Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                CompletionStatus = NTStatus.STATUS_SUCCESS,
                Buffer = IntPtr.Zero,
                Offset = offset,
                Length = 0,
            });
        CfExecute(opInfo, ref opParams).ThrowIfFailed();
    }

"""
if "TransferDataEmptySuccess" not in t.split("TryPutHydrateCache")[0]:
    t = t.replace("    private static void TryPutHydrateCache", helper.replace("\n", nl) + "    private static void TryPutHydrateCache", 1)

p.write_text(t, encoding="utf-8", newline="")
print("EOF soft OK")