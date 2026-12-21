using System.ComponentModel.DataAnnotations;

namespace webapi.Controllers.API.Data.TrackLead
{
    public class SubmitTrackLeadRequest
    {
        [Required, MaxLength(120)]
        public string ContactName { get; set; } = null!;

        [Required, MaxLength(160)]
        public string TrackName { get; set; } = null!;

        // [EmailAddress] alone only checks for a single '@', so "a@b" passes. The pattern
        // additionally requires a dotted domain with no whitespace. It is deliberately loose
        // about the local part (apostrophes and plus signs are legitimate there).
        [Required, EmailAddress, MaxLength(200)]
        [RegularExpression(@"^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$", ErrorMessage = "Enter a valid email address.")]
        public string Email { get; set; } = null!;

        // Digits plus what people actually type in phone numbers: punctuation, a slash or
        // comma separator, and an extension marker ("+1 (603) 555-0100 ext 12",
        // "030/1234567"). At least 7 digits is enforced in the controller. Keep this
        // pattern in step with phoneCharsOk in vueapp/src/views/ForTracks.vue.
        [MaxLength(40)]
        [RegularExpression(@"^(?:[0-9+()\-.\s/,#]|[eE][xX][tT]|[xX])*$",
            ErrorMessage = "Phone can only contain digits, spaces, + ( ) - . / , # and an extension (x or ext).")]
        public string? Phone { get; set; }

        [MaxLength(4000)]
        public string? Message { get; set; }

        // Honeypot. The form renders this field off-screen, so a person never fills it in;
        // form-filling bots do. A non-empty value means the submission is dropped silently.
        // Named "Website" because that is a field bots are eager to complete.
        [MaxLength(400)]
        public string? Website { get; set; }
    }
}
