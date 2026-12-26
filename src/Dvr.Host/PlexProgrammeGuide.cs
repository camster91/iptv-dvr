namespace Dvr.Host;

internal static class PlexProgrammeGuide
{
    // Resolve the booked airing, including retained evidence after it leaves the current guide.
    // Both the Plex tuner and finalized files use this projection for episode numbering.
    internal const string Jobs = """
        SELECT s.*, CASE WHEN s.category<>'movie' AND s.number IS NOT NULL AND
          (s.episode_key GLOB 'xmltv_ns:*.*.*' OR
            (SELECT COUNT(DISTINCT v.episode_key) FROM series_airing_numbers vn JOIN guide_airings v ON v.id=vn.airing_id
             WHERE (vn.number=s.number OR vn.booked_number=s.number) AND v.guide_id=s.guide_id
               AND v.identity='verified' AND dvr_fold(v.title)=dvr_fold(s.title))<=1)
          THEN s.number END AS export_number FROM (
            SELECT j.id AS job_id,j.recording_id,j.state,j.title,j.start_ms,j.end_ms,
              a.subtitle,a.description,p.category,p.episode_key,a.guide_id,
              CASE WHEN n.booked_number IS NOT NULL AND n.number IS NOT NULL AND n.booked_number<>n.number THEN NULL
                ELSE COALESCE(n.booked_number,n.number,
                  CASE WHEN a.season_number BETWEEN 1 AND 99 AND a.episode_number BETWEEN 1 AND 999
                    AND COALESCE(a.description,'') NOT GLOB 'S[0-9][0-9] E[0-9]*'
                    THEN a.season_number*1000+a.episode_number END) END AS number
            FROM jobs j LEFT JOIN programmes p ON p.id=j.programme_id
            LEFT JOIN guide_airings a ON a.id=p.airing_id LEFT JOIN series_airing_numbers n ON n.airing_id=a.id
          ) s
        """;
}
