export interface MenuItem {
  label?: string;
  icon?: import('../icons').IconName;
  hint?: string;
  onclick?: () => void;
  header?: boolean;
  separator?: boolean;
  disabled?: boolean;
  checked?: boolean;
}

export interface Option {
  value: string;
  label: string;
}
