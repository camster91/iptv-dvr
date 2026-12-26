import {text} from './core';
import type {Dict} from './core';

export default function ProgrammeDetails({programme, compact = false}: {programme?: Dict; compact?: boolean}) {
  if (!programme) return null;
  const season = programme.seasonNumber, episode = programme.episodeNumber;
  const numbers = [typeof season === 'number' ? `Season ${season}` : '', typeof episode === 'number' ? `Episode ${episode}` : ''].filter(Boolean);
  return <div className="programme-details">
    {text(programme.subtitle) && <p><strong>{text(programme.subtitle)}</strong></p>}
    {text(programme.description) && <p>{text(programme.description)}</p>}
    {(numbers.length > 0 || programme.isNew === true || programme.isRepeat === true) && <p className="note">{[...numbers,programme.isNew === true ? 'New' : '',programme.isRepeat === true ? 'Repeat' : ''].filter(Boolean).join(' · ')}</p>}
    {text(programme.originalAirDate) && <p className="note">First broadcast: {text(programme.originalAirDate)}</p>}
  </div>;
}
