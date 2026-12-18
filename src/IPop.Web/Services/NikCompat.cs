namespace IPop.Web.Services;

/// NIK step D (item 261): the NIK-keyed client paths that still have callers. Each is marked [Obsolete(Plan)] so the
/// compiler lists the remaining call-sites for their module owners; none is removed while a caller is left.
public static class NikCompat
{
    public const string Plan =
        "NIK step D (item 261): pass the user id (Guid). The string/NIK form stays only as compat for rows without a user id "
        + "and old NIK bookmarks (admins may still see NIK); removed in step E once every caller passes a Guid.";
}
