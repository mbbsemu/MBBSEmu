using System;
using System.Text;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     Struct that holds the multilingual information for a user (LINGO.H).
    ///
    ///     In MajorBBS v10 SDK (LINGO.H), LNGEXT is (1+3+1) = 5 bytes, giving sizeof(struct lingo) = 149 bytes
    ///     (all CHAR arrays, align = 1). 16-bit keeps legacy Size = 146 for existing compatibility.
    /// </summary>
    public class LingoStruct
    {
        private const int LanguageNameSize = 16;
        private const int LanguageDescriptionSize = 51;
        private const int LanguageFileExtensionSize = 4;
        private const int LanguageFileExtensionSize32 = 5; // LNGEXT = (1+3+1) in LINGO.H
        private const int LanguageEditorSize = 41;
        private const int LanguageYesNoOptionSize = 13;

        public bool Is32Bit { get; }

        public byte[] name
        {
            get => new ReadOnlySpan<byte>(Data).Slice(0, LanguageNameSize).ToArray();
            set => Array.Copy(value, 0, Data, 0, value.Length);
        }

        public const ushort Size = LanguageNameSize + LanguageDescriptionSize + (LanguageFileExtensionSize * 3) +
                                   LanguageEditorSize + (LanguageYesNoOptionSize * 2);

        public const ushort Size32 = LanguageNameSize + LanguageDescriptionSize + (LanguageFileExtensionSize32 * 3) +
                                     LanguageEditorSize + (LanguageYesNoOptionSize * 2);

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public readonly byte[] Data;

        public LingoStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
            name = Encoding.ASCII.GetBytes("ansi");
        }
    }
}
