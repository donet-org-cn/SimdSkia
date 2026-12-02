using System.Globalization;
namespace SimdSkia.Pdf;

// Adobe CFF standard strings, predefined charsets and PDF encodings.
// The standard data tables were generated using FontTools and Adobe Glyph List.
internal static class PdfGlyphNames
{
    internal static readonly string[] Standard = (".notdef space exclam quotedbl numbersign dollar percent ampersand quoteright parenleft parenright asterisk plus comma "
        + "hyphen period slash zero one two three four five six seven eight nine colon semicolon less equal greater question at A B"
        + " C D E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash bracketright asciicircum underscore quoteleft a b"
        + " c d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright asciitilde exclamdown cent sterling fraction "
        + "yen florin section currency quotesingle quotedblleft guillemotleft guilsinglleft guilsinglright fi fl endash dagger "
        + "daggerdbl periodcentered paragraph bullet quotesinglbase quotedblbase quotedblright guillemotright ellipsis perthousand "
        + "questiondown grave acute circumflex tilde macron breve dotaccent dieresis ring cedilla hungarumlaut ogonek caron emdash "
        + "AE ordfeminine Lslash Oslash OE ordmasculine ae dotlessi lslash oslash oe germandbls onesuperior logicalnot mu trademark"
        + " Eth onehalf plusminus Thorn onequarter divide brokenbar degree thorn threequarters twosuperior registered minus eth "
        + "multiply threesuperior copyright Aacute Acircumflex Adieresis Agrave Aring Atilde Ccedilla Eacute Ecircumflex Edieresis "
        + "Egrave Iacute Icircumflex Idieresis Igrave Ntilde Oacute Ocircumflex Odieresis Ograve Otilde Scaron Uacute Ucircumflex "
        + "Udieresis Ugrave Yacute Ydieresis Zcaron aacute acircumflex adieresis agrave aring atilde ccedilla eacute ecircumflex "
        + "edieresis egrave iacute icircumflex idieresis igrave ntilde oacute ocircumflex odieresis ograve otilde scaron uacute "
        + "ucircumflex udieresis ugrave yacute ydieresis zcaron exclamsmall Hungarumlautsmall dollaroldstyle dollarsuperior "
        + "ampersandsmall Acutesmall parenleftsuperior parenrightsuperior twodotenleader onedotenleader zerooldstyle oneoldstyle "
        + "twooldstyle threeoldstyle fouroldstyle fiveoldstyle sixoldstyle sevenoldstyle eightoldstyle nineoldstyle commasuperior "
        + "threequartersemdash periodsuperior questionsmall asuperior bsuperior centsuperior dsuperior esuperior isuperior "
        + "lsuperior msuperior nsuperior osuperior rsuperior ssuperior tsuperior ff ffi ffl parenleftinferior parenrightinferior "
        + "Circumflexsmall hyphensuperior Gravesmall Asmall Bsmall Csmall Dsmall Esmall Fsmall Gsmall Hsmall Ismall Jsmall Ksmall "
        + "Lsmall Msmall Nsmall Osmall Psmall Qsmall Rsmall Ssmall Tsmall Usmall Vsmall Wsmall Xsmall Ysmall Zsmall colonmonetary "
        + "onefitted rupiah Tildesmall exclamdownsmall centoldstyle Lslashsmall Scaronsmall Zcaronsmall Dieresissmall Brevesmall "
        + "Caronsmall Dotaccentsmall Macronsmall figuredash hypheninferior Ogoneksmall Ringsmall Cedillasmall questiondownsmall "
        + "oneeighth threeeighths fiveeighths seveneighths onethird twothirds zerosuperior foursuperior fivesuperior sixsuperior "
        + "sevensuperior eightsuperior ninesuperior zeroinferior oneinferior twoinferior threeinferior fourinferior fiveinferior "
        + "sixinferior seveninferior eightinferior nineinferior centinferior dollarinferior periodinferior commainferior "
        + "Agravesmall Aacutesmall Acircumflexsmall Atildesmall Adieresissmall Aringsmall AEsmall Ccedillasmall Egravesmall "
        + "Eacutesmall Ecircumflexsmall Edieresissmall Igravesmall Iacutesmall Icircumflexsmall Idieresissmall Ethsmall Ntildesmall"
        + " Ogravesmall Oacutesmall Ocircumflexsmall Otildesmall Odieresissmall OEsmall Oslashsmall Ugravesmall Uacutesmall "
        + "Ucircumflexsmall Udieresissmall Yacutesmall Thornsmall Ydieresissmall 001.000 001.001 001.002 001.003 Black Bold Book "
        + "Light Medium Regular Roman Semibold").Split(' ');
    internal static readonly string[] StandardEncoding = (".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef space exclam quotedbl numbersign dollar percent ampersand quoteright parenleft parenright asterisk plus "
        + "comma hyphen period slash zero one two three four five six seven eight nine colon semicolon less equal greater question "
        + "at A B C D E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash bracketright asciicircum underscore "
        + "quoteleft a b c d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright asciitilde .notdef .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef exclamdown cent sterling fraction yen florin section currency quotesingle quotedblleft guillemotleft "
        + "guilsinglleft guilsinglright fi fl .notdef endash dagger daggerdbl periodcentered .notdef paragraph bullet "
        + "quotesinglbase quotedblbase quotedblright guillemotright ellipsis perthousand .notdef questiondown .notdef grave acute "
        + "circumflex tilde macron breve dotaccent dieresis .notdef ring cedilla .notdef hungarumlaut ogonek caron emdash .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + "AE .notdef ordfeminine .notdef .notdef .notdef .notdef Lslash Oslash OE ordmasculine .notdef .notdef .notdef .notdef "
        + ".notdef ae .notdef .notdef .notdef dotlessi .notdef .notdef lslash oslash oe germandbls .notdef .notdef .notdef .notdef").Split(' ');
    internal static readonly string[] WinAnsi = (".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef space exclam quotedbl numbersign dollar percent ampersand quotesingle parenleft parenright asterisk plus"
        + " comma hyphen period slash zero one two three four five six seven eight nine colon semicolon less equal greater question"
        + " at A B C D E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash bracketright asciicircum underscore grave "
        + "a b c d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright asciitilde .notdef Euro .notdef "
        + "quotesinglbase florin quotedblbase ellipsis dagger daggerdbl circumflex perthousand Scaron guilsinglleft OE .notdef "
        + "Zcaron .notdef .notdef quoteleft quoteright quotedblleft quotedblright bullet endash emdash tilde trademark scaron "
        + "guilsinglright oe .notdef zcaron Ydieresis space exclamdown cent sterling currency yen brokenbar section dieresis "
        + "copyright ordfeminine guillemotleft logicalnot hyphen registered macron degree plusminus .notdef .notdef acute mu "
        + "paragraph periodcentered cedilla .notdef ordmasculine guillemotright onequarter onehalf threequarters questiondown "
        + "Agrave Aacute Acircumflex Atilde Adieresis Aring AE Ccedilla Egrave Eacute Ecircumflex Edieresis Igrave Iacute "
        + "Icircumflex Idieresis Eth Ntilde Ograve Oacute Ocircumflex Otilde Odieresis multiply Oslash Ugrave Uacute Ucircumflex "
        + "Udieresis Yacute Thorn germandbls agrave aacute acircumflex atilde adieresis aring ae ccedilla egrave eacute ecircumflex"
        + " edieresis igrave iacute icircumflex idieresis eth ntilde ograve oacute ocircumflex otilde odieresis divide oslash "
        + "ugrave uacute ucircumflex udieresis yacute thorn ydieresis").Split(' ');
    internal static readonly string[] MacRoman = (".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef .notdef "
        + ".notdef .notdef space exclam quotedbl numbersign dollar percent ampersand quotesingle parenleft parenright asterisk plus"
        + " comma hyphen period slash zero one two three four five six seven eight nine colon semicolon less equal greater question"
        + " at A B C D E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash bracketright asciicircum underscore grave "
        + "a b c d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright asciitilde .notdef Adieresis Aring Ccedilla"
        + " Eacute Ntilde Odieresis Udieresis aacute agrave acircumflex adieresis atilde aring ccedilla eacute egrave ecircumflex "
        + "edieresis iacute igrave icircumflex idieresis ntilde oacute ograve ocircumflex odieresis otilde uacute ugrave "
        + "ucircumflex udieresis dagger degree cent sterling section bullet paragraph germandbls registered copyright trademark "
        + "acute dieresis notequal AE Oslash infinity plusminus lessequal greaterequal yen mu partialdiff summation product pi "
        + "integral ordfeminine ordmasculine .notdef ae oslash questiondown exclamdown logicalnot radical florin approxequal Delta "
        + "guillemotleft guillemotright ellipsis space Agrave Atilde Otilde OE oe endash emdash quotedblleft quotedblright "
        + "quoteleft quoteright divide lozenge ydieresis Ydieresis fraction Euro guilsinglleft guilsinglright .notdef .notdef "
        + "daggerdbl periodcentered quotesinglbase quotedblbase perthousand Acircumflex Ecircumflex Aacute Edieresis Egrave Iacute "
        + "Icircumflex Idieresis Igrave Oacute Ocircumflex .notdef Ograve Uacute Ucircumflex Ugrave dotlessi circumflex tilde "
        + "macron breve dotaccent ring cedilla hungarumlaut ogonek caron").Split(' ');
    internal static ReadOnlySpan<ushort> Expert => [0,1,229,230,231,232,233,234,235,236,237,238,13,14,15,99,239,240,241,242,243,244,245,246,247,248,27,28,249,250,251,252,253,254,255,256,257,258,259,260,261,262,263,264,265,266,109,110,267,268,269,270,271,272,273,274,275,276,277,278,279,280,281,282,283,284,285,286,287,288,289,290,291,292,293,294,295,296,297,298,299,300,301,302,303,304,305,306,307,308,309,310,311,312,313,314,315,316,317,318,158,155,163,319,320,321,322,323,324,325,326,150,164,169,327,328,329,330,331,332,333,334,335,336,337,338,339,340,341,342,343,344,345,346,347,348,349,350,351,352,353,354,355,356,357,358,359,360,361,362,363,364,365,366,367,368,369,370,371,372,373,374,375,376,377,378];
    internal static ReadOnlySpan<ushort> ExpertSubset => [0,1,231,232,235,236,237,238,13,14,15,99,239,240,241,242,243,244,245,246,247,248,27,28,249,250,251,253,254,255,256,257,258,259,260,261,262,263,264,265,266,109,110,267,268,269,270,272,300,301,302,305,314,315,158,155,163,320,321,322,323,324,325,326,150,164,169,327,328,329,330,331,332,333,334,335,336,337,338,339,340,341,342,343,344,345,346];
    private static ReadOnlySpan<ushort> Scalars => [0,32,33,34,35,36,37,38,8217,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59,60,61,62,63,64,65,66,67,68,69,70,71,72,73,74,75,76,77,78,79,80,81,82,83,84,85,86,87,88,89,90,91,92,93,94,95,8216,97,98,99,100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,115,116,117,118,119,120,121,122,123,124,125,126,161,162,163,8260,165,402,167,164,39,8220,171,8249,8250,64257,64258,8211,8224,8225,183,182,8226,8218,8222,8221,187,8230,8240,191,96,180,710,732,175,728,729,168,730,184,733,731,711,8212,198,170,321,216,338,186,230,305,322,248,339,223,185,172,181,8482,208,189,177,222,188,247,166,176,254,190,178,174,8722,240,215,179,169,193,194,196,192,197,195,199,201,202,203,200,205,206,207,204,209,211,212,214,210,213,352,218,219,220,217,221,376,381,225,226,228,224,229,227,231,233,234,235,232,237,238,239,236,241,243,244,246,242,245,353,250,251,252,249,253,255,382,63265,63224,63268,63204,63270,63412,8317,8318,8229,8228,63280,63281,63282,63283,63284,63285,63286,63287,63288,63289,63202,63198,63208,63295,63209,63210,63200,63211,63212,63213,63214,63215,8319,63216,63217,63218,63219,64256,64259,64260,8333,8334,63222,63206,63328,63329,63330,63331,63332,63333,63334,63335,63336,63337,63338,63339,63340,63341,63342,63343,63344,63345,63346,63347,63348,63349,63350,63351,63352,63353,63354,8353,63196,63197,63230,63393,63394,63225,63229,63231,63400,63220,63221,63223,63407,8210,63205,63227,63228,63416,63423,8539,8540,8541,8542,8531,8532,8304,8308,8309,8310,8311,8312,8313,8320,8321,8322,8323,8324,8325,8326,8327,8328,8329,63199,63203,63207,63201,63456,63457,63458,63459,63460,63461,63462,63463,63464,63465,63466,63467,63468,63469,63470,63471,63472,63473,63474,63475,63476,63477,63478,63226,63480,63481,63482,63483,63484,63485,63486,63487,0,0,0,0,0,0,0,0,0,0,0,0];
    // Adobe TN 5176, Appendix B, ExpertEncoding character codes to standard SIDs.
    internal static ReadOnlySpan<ushort> ExpertEncoding => [
        0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
        1,229,230,0,231,232,233,234,235,236,237,238,13,14,15,99,
        239,240,241,242,243,244,245,246,247,248,27,28,249,250,251,252,
        0,253,254,255,256,257,0,0,0,258,0,0,259,260,261,262,
        0,0,263,264,265,0,266,109,110,267,268,269,0,270,271,272,
        273,274,275,276,277,278,279,280,281,282,283,284,285,286,287,288,
        289,290,291,292,293,294,295,296,297,298,299,300,301,302,303,0,
        0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
        0,304,305,306,0,0,307,308,309,310,311,0,312,0,0,313,
        0,0,314,315,0,0,316,317,318,0,0,0,158,155,163,319,
        320,321,322,323,324,325,0,0,326,150,164,169,327,328,329,330,
        331,332,333,334,335,336,337,338,339,340,341,342,343,344,345,346,
        347,348,349,350,351,352,353,354,355,356,357,358,359,360,361,362,
        363,364,365,366,367,368,369,370,371,372,373,374,375,376,377,378];
    internal static string EncodedName(int code, string encoding) => (encoding=="MacRomanEncoding"?MacRoman:WinAnsi)[code];
    internal static int Unicode(string name)
    {
        if (name.Length==1) return name[0];
        var radix = name.StartsWith("uni",StringComparison.Ordinal) && name.Length==7 ? name.AsSpan(3) :
            name.StartsWith('u') && name.Length is >=5 and <=7 ? name.AsSpan(1) : default;
        if (!radix.IsEmpty && int.TryParse(radix,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int value)) return value;
        int id=Array.IndexOf(Standard,name);
        return id>=0?Scalars[id]:name switch { "Euro"=>0x20ac,"afii61289"=>0x2113,_=>-1 };
    }
}
