import type { CSSProperties } from 'react';
import './kinetic-wheel.css';

const TREADS = Array.from({ length: 44 }, (_, index) => index);
const LAYERS = Array.from({ length: 15 }, (_, index) => index);
const SPOKES = Array.from({ length: 5 }, (_, index) => index);

/** Decorative, CSS-built automotive sculpture. No data or controls live here. */
export function KineticWheel({ className = '' }: { className?: string }) {
  return (
    <div className={`kinetic-wheel ${className}`} aria-hidden="true">
      <div className="kinetic-wheel__backlight" />
      <div className="kinetic-wheel__stage">
        <div className="kinetic-wheel__floor-glow" />
        <div className="kinetic-wheel__pedestal"><span /><i /></div>
        <div className="kinetic-wheel__shadow" />
        <div className="kinetic-wheel__assembly">
          <div className="kinetic-wheel__rotor">
            {LAYERS.map((layer) => (
              <span key={layer} className="kinetic-wheel__tire-layer" style={{ '--depth': `${(layer - 7) * 3}px` } as CSSProperties} />
            ))}
            {TREADS.map((tread) => (
              <span key={tread} className="kinetic-wheel__tread" style={{ '--angle': `${tread * (360 / TREADS.length)}deg` } as CSSProperties} />
            ))}
            <div className="kinetic-wheel__sidewall kinetic-wheel__sidewall--back" />
            <div className="kinetic-wheel__sidewall kinetic-wheel__sidewall--front"><span /><i /></div>
            <div className="kinetic-wheel__brake-disc" />
            <div className="kinetic-wheel__rim">
              <span className="kinetic-wheel__rim-barrel" />
              {SPOKES.map((spoke) => (
                <div key={spoke} className="kinetic-wheel__spoke" style={{ '--angle': `${spoke * 72}deg` } as CSSProperties}>
                  <span className="kinetic-wheel__spoke-stem" />
                  <span className="kinetic-wheel__spoke-fork kinetic-wheel__spoke-fork--left" />
                  <span className="kinetic-wheel__spoke-fork kinetic-wheel__spoke-fork--right" />
                </div>
              ))}
              <span className="kinetic-wheel__hub">
                {SPOKES.map((bolt) => <i key={bolt} style={{ '--angle': `${bolt * 72}deg` } as CSSProperties} />)}
                <b />
              </span>
              <span className="kinetic-wheel__valve" />
            </div>
          </div>
          <div className="kinetic-wheel__caliper"><span /><span /><span /></div>
        </div>
        <div className="kinetic-wheel__ground-mark kinetic-wheel__ground-mark--left" />
        <div className="kinetic-wheel__ground-mark kinetic-wheel__ground-mark--right" />
      </div>
    </div>
  );
}
